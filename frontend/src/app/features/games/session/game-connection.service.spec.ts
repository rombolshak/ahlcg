import { TestBed } from '@angular/core/testing';
import { HubConnection } from '@microsoft/signalr';
import { firstValueFrom } from 'rxjs';
import { vi } from 'vitest';
import { GAME_HUB_CONNECTION_FACTORY, GameConnectionService } from './game-connection.service';

const syncId = '00000000-0000-7000-8000-000000000001';
const known = { syncId, version: 2, gameVersion: 1 };
const snapshot = {
  envelope: { syncId, version: 2, engine: { gameVersion: 1, inviteCode: null, members: [], rewind: { targets: [], proposal: null } }, game: {} },
  actions: {},
};

describe('GameConnectionService', () => {
  let service: GameConnectionService;
  let handlers: Map<string, (value: unknown) => void>;
  let invoke: ReturnType<typeof vi.fn>;
  let stop: ReturnType<typeof vi.fn>;
  let factory: ReturnType<typeof vi.fn>;
  let reconnecting: () => void;
  let reconnected: () => void;
  let close: () => void;
  beforeEach(() => {
    handlers = new Map();
    invoke = vi.fn().mockResolvedValue(null);
    stop = vi.fn().mockResolvedValue(undefined);
    const connection = {
      on: (name: string, handler: (value: unknown) => void) => handlers.set(name, handler),
      onreconnecting: (callback: () => void) => {
        reconnecting = callback;
      },
      onreconnected: (callback: () => void) => {
        reconnected = callback;
      },
      onclose: (callback: () => void) => {
        close = callback;
      },
      start: vi.fn().mockResolvedValue(undefined),
      stop,
      invoke,
    } as unknown as HubConnection;
    factory = vi.fn().mockReturnValue(connection);
    TestBed.configureTestingModule({ providers: [{ provide: GAME_HUB_CONNECTION_FACTORY, useValue: factory }] });
    service = TestBed.inject(GameConnectionService);
    service.connect('game');
  });
  it('should use an explicit null hint and validate a snapshot', async () => {
    invoke.mockResolvedValue(snapshot);
    expect(await firstValueFrom(service.getState(null))).toEqual(snapshot);
    expect(invoke).toHaveBeenCalledWith('GetState', null);
  });
  it.each([3, -1])('should send confirmed state and return the action result %s', async result => {
    invoke.mockResolvedValue(result);
    expect(await firstValueFrom(service.execute('add', known))).toBe(result);
    expect(invoke).toHaveBeenCalledWith('Execute', 'add', known);
  });
  it.each([0, -2, 1.5, null, true])('should reject an invalid action result %s', async result => {
    invoke.mockResolvedValue(result);
    await expect(firstValueFrom(service.execute('add', known))).rejects.toBeDefined();
  });
  it('should reject malformed wire values', async () => {
    invoke.mockResolvedValue({ ...snapshot, envelope: { ...snapshot.envelope, engine: { ...snapshot.envelope.engine, members: 'bad' } } });
    await expect(firstValueFrom(service.getState(null))).rejects.toBeDefined();
  });
  it('should validate grouped rewind proposals in snapshots', async () => {
    const rewind = {
      targets: [{ checkpointId: 'undo', version: 1 }],
      proposal: {
        id: syncId,
        sourceGameVersion: 2,
        requesterId: 'one',
        destination: { checkpointId: 'undo', version: 1 },
        requiredVoterIds: ['two'],
        approvedVoterIds: [],
        status: 'pending',
        rejectedByUserId: null,
      },
    };
    const withProposal = { ...snapshot, envelope: { ...snapshot.envelope, engine: { ...snapshot.envelope.engine, rewind } } };
    invoke.mockResolvedValue(withProposal);
    expect(await firstValueFrom(service.getState(null))).toEqual(withProposal);
    invoke.mockResolvedValue({
      ...withProposal,
      envelope: {
        ...withProposal.envelope,
        engine: { ...withProposal.envelope.engine, rewind: { ...rewind, proposal: { ...rewind.proposal, status: 'unknown' } } },
      },
    });
    await expect(firstValueFrom(service.getState(null))).rejects.toBeDefined();
  });
  it('should reject a capacity refusal', async () => {
    invoke.mockResolvedValue('OutsideAllowedRange');
    await expect(firstValueFrom(service.setMembersCount(5, known))).rejects.toThrow('OutsideAllowedRange');
  });
  it('should stop after Exit', () => {
    handlers.get('Exit')?.('NotAMember');
    expect(service.state()).toEqual({ status: 'disconnected', reason: 'server_rejected' });
    expect(stop).toHaveBeenCalledOnce();
  });
  it('should ignore a response from a replaced connection', async () => {
    let resolve: (value: unknown) => void = () => undefined;
    invoke.mockReturnValue(
      new Promise<unknown>(r => {
        resolve = r;
      }),
    );
    const answer = firstValueFrom(service.getState(null));
    service.disconnect();
    resolve(snapshot);
    await expect(answer).rejects.toThrow('Connection was replaced.');
  });
  it('should deduplicate a connection and replace it for another game', () => {
    service.connect('game');
    expect(factory).toHaveBeenCalledOnce();
    service.connect('another');
    expect(stop).toHaveBeenCalledOnce();
    expect(factory).toHaveBeenCalledTimes(2);
  });
  it('should track reconnect and close', async () => {
    await Promise.resolve();
    reconnecting();
    expect(service.state().status).toBe('connecting');
    reconnected();
    expect(service.state().status).toBe('connected');
    close();
    expect(service.state()).toEqual({ status: 'disconnected', reason: 'network_error' });
  });
  it('should retain Exit when start completes later', async () => {
    handlers.get('Exit')?.('NotAMember');
    await Promise.resolve();
    expect(service.state()).toEqual({ status: 'disconnected', reason: 'server_rejected' });
  });
  it('should preserve an error when Exit interrupts self-removal', async () => {
    let reject: (error: Error) => void = () => undefined;
    invoke.mockReturnValue(
      new Promise<unknown>((_, fail) => {
        reject = fail;
      }),
    );
    const result = firstValueFrom(service.removeMember('self', known));
    handlers.get('Exit')?.('NotAMember');
    reject(new Error('connection closed'));
    await expect(result).rejects.toThrow('connection closed');
  });
  it('should validate Ping and roster responses', async () => {
    invoke
      .mockResolvedValueOnce('2026-01-01T00:00:00Z')
      .mockResolvedValueOnce('bad')
      .mockResolvedValueOnce([{ userId: 'one' }]);
    expect(await firstValueFrom(service.ping())).toEqual(new Date('2026-01-01T00:00:00Z'));
    await expect(firstValueFrom(service.ping())).rejects.toBeDefined();
    await expect(firstValueFrom(service.members())).rejects.toBeDefined();
  });
  it('should fence a response across a reconnect on the same connection', async () => {
    let resolve: (value: unknown) => void = () => undefined;
    invoke.mockReturnValue(
      new Promise<unknown>(r => {
        resolve = r;
      }),
    );
    const result = firstValueFrom(service.getState(null));
    reconnecting();
    reconnected();
    resolve(snapshot);
    await expect(result).rejects.toThrow('Connection was replaced.');
  });
});

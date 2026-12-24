import { inject, InjectionToken, Service, signal, Signal } from '@angular/core';
import { HubConnection, HubConnectionBuilder } from '@microsoft/signalr';
import { ArkErrors, type } from 'arktype';
import { from, map, Observable, Subject, throwError } from 'rxjs';

export type ExitReason = 'NotAMember';
export type DisconnectedReason = 'initial' | 'server_rejected' | 'network_error';
export type GameConnectionState = { status: 'disconnected'; reason: DisconnectedReason } | { status: 'connecting' } | { status: 'connected' };
const exitReason = type("'NotAMember'");
const pingTimestamp = type('string.date.parse');
const gameMember = type({ userId: 'string', userName: 'string | null', isAnonymous: 'boolean' });
const memberCommandResult = type("'NotAMember' | 'LastMember' | 'BelowMemberCount' | 'OutsideAllowedRange' | null");
const executeResult = type('-1 | 0 < number.integer <= 2147483647');
const operation = type({ op: "'add' | 'replace' | 'test'", path: 'string', value: 'unknown' })
  .or({ op: "'remove'", path: 'string' })
  .or({ op: "'move' | 'copy'", from: 'string', path: 'string' });
const actions = type({ '[string]': operation.array() });
const rewindTarget = type({ checkpointId: 'string', version: 'number.integer' });
const rewindProposal = type({
  id: 'string.uuid',
  sourceGameVersion: 'number.integer',
  requesterId: 'string',
  destination: rewindTarget,
  requiredVoterIds: 'string[]',
  approvedVoterIds: 'string[]',
  status: "'pending' | 'rewound' | 'rejected' | 'invalidated'",
  rejectedByUserId: 'string | null',
});
export const engineState = type({
  gameVersion: 'number.integer',
  inviteCode: 'string | null',
  members: type({ userId: 'string | null', isOnline: 'boolean' }).array(),
  rewind: { targets: rewindTarget.array(), proposal: rewindProposal.or('null') },
});
const memberState = type({ envelope: { syncId: 'string.uuid', version: 'number.integer', engine: engineState, game: 'unknown' }, actions }).or('null');
const stateChange = type({
  syncId: 'string.uuid',
  version: 'number.integer',
  enginePatch: operation.array(),
  gamePatch: operation.array(),
  actions: actions.or('null'),
});
export type GameMember = typeof gameMember.infer;
export type EngineState = typeof engineState.infer;
export type MemberSnapshot = NonNullable<typeof memberState.infer>;
export type EnvelopeDelta = typeof stateChange.infer;
export interface KnownState {
  syncId: string;
  version: number;
  gameVersion: number;
}
export type MemberStateEvent = { kind: 'sync'; reason: 'connect' | 'reconnect' | 'reset' } | { kind: 'suspend' } | { kind: 'change'; change: EnvelopeDelta };
export type GameHubConnectionFactory = (url: string) => HubConnection;
export const GAME_HUB_CONNECTION_FACTORY = new InjectionToken<GameHubConnectionFactory>('Game hub connection factory', {
  factory: () => url => new HubConnectionBuilder().withUrl(url).withAutomaticReconnect().build(),
});

@Service()
export class GameConnectionService {
  private readonly connectionFactory = inject(GAME_HUB_CONNECTION_FACTORY);
  private readonly _state = signal<GameConnectionState>({ status: 'disconnected', reason: 'initial' });
  public readonly state: Signal<GameConnectionState> = this._state.asReadonly();
  private readonly events = new Subject<MemberStateEvent>();
  public readonly memberStateEvents: Observable<MemberStateEvent> = this.events.asObservable();
  private connection: HubConnection | undefined;
  private gameId: string | undefined;
  private epoch = 0;

  public connect(gameId: string): void {
    if (this.gameId === gameId) return;
    this.close('initial');
    const connection = this.connectionFactory(`/api/game?gameId=${gameId}`);
    this.connection = connection;
    this.gameId = gameId;
    connection.onreconnecting(() => {
      if (this.connection === connection) {
        this.epoch++;
        this._state.set({ status: 'connecting' });
        this.events.next({ kind: 'suspend' });
      }
    });
    connection.onreconnected(() => {
      if (this.connection !== connection) return;
      this._state.set({ status: 'connected' });
      this.events.next({ kind: 'sync', reason: 'reconnect' });
    });
    connection.onclose(() => {
      if (this.connection === connection) {
        this.events.next({ kind: 'suspend' });
        this.close('network_error');
      }
    });
    connection.on('Exit', (reason: unknown) => {
      if (this.connection !== connection) return;
      const validated = exitReason(reason);
      if (validated instanceof ArkErrors) return validated.throw();
      this.events.next({ kind: 'suspend' });
      this.close('server_rejected');
    });
    connection.on('EnvelopeChanged', (payload: unknown) => {
      if (this.connection !== connection) return;
      const validated = stateChange(payload);
      if (validated instanceof ArkErrors) return validated.throw();
      this.events.next({ kind: 'change', change: validated });
    });
    connection.on('ResetRequired', () => {
      if (this.connection === connection) this.events.next({ kind: 'sync', reason: 'reset' });
    });
    this._state.set({ status: 'connecting' });
    connection.start().then(
      () => {
        if (this.connection !== connection) return;
        this._state.set({ status: 'connected' });
        this.events.next({ kind: 'sync', reason: 'connect' });
      },
      () => {
        if (this.connection === connection) this.close('network_error');
      },
    );
  }
  public disconnect(): void {
    this.close('initial');
  }
  public ping(): Observable<Date> {
    return this.invoke('Ping').pipe(
      map(value => {
        const validated = pingTimestamp(value);
        if (validated instanceof ArkErrors) return validated.throw();
        return validated;
      }),
    );
  }
  public getState(known: KnownState | null): Observable<MemberSnapshot | null> {
    return this.invoke('GetState', known).pipe(
      map(value => {
        const validated = memberState(value);
        if (validated instanceof ArkErrors) return validated.throw();
        return validated;
      }),
    );
  }
  public execute(action: string, known: KnownState): Observable<number> {
    return this.invoke('Execute', action, known).pipe(
      map(value => {
        const validated = executeResult(value);
        if (validated instanceof ArkErrors) return validated.throw();
        return validated;
      }),
    );
  }
  public members(): Observable<GameMember[]> {
    return this.invoke('GetMembers').pipe(
      map(value => {
        const validated = gameMember.array()(value);
        if (validated instanceof ArkErrors) return validated.throw();
        return validated;
      }),
    );
  }
  public removeMember(userId: string, known: KnownState): Observable<void> {
    return this.memberCommand('RemoveMember', userId, known);
  }
  public setMembersCount(count: number, known: KnownState): Observable<void> {
    return this.memberCommand('SetMemberCount', count, known);
  }
  private memberCommand(method: string, argument: string | number, known: KnownState): Observable<void> {
    return this.invoke(method, argument, known).pipe(
      map(value => {
        const validated = memberCommandResult(value);
        if (validated instanceof ArkErrors) return validated.throw();
        if (validated !== null) throw new Error(validated);
      }),
    );
  }
  private invoke(method: string, ...args: unknown[]): Observable<unknown> {
    const connection = this.connection;
    if (!connection) return throwError(() => new Error('Cannot invoke without an active connection.'));
    const epoch = this.epoch;
    return from(connection.invoke<unknown>(method, ...args)).pipe(
      map(value => {
        if (this.connection !== connection || this.epoch !== epoch) throw new Error('Connection was replaced.');
        return value;
      }),
    );
  }
  private close(reason: DisconnectedReason): void {
    const connection = this.connection;
    this.connection = undefined;
    this.epoch++;
    this.gameId = undefined;
    void connection?.stop();
    this._state.set({ status: 'disconnected', reason });
  }
}

import { TestBed } from '@angular/core/testing';
import { signalStore } from '@ngrx/signals';
import { type } from 'arktype';
import { Observable, Subject, of, throwError } from 'rxjs';
import { vi } from 'vitest';
import { EnvelopeDelta, GameConnectionService, MemberSnapshot, MemberStateEvent } from './game-connection.service';
import { withGameSession } from './with-game-session';

const syncId = '00000000-0000-7000-8000-000000000001';
const TestStore = signalStore(withGameSession(type({ items: 'string[]' })));
const snapshot = (version: number, items: string[] = []): MemberSnapshot => ({
  envelope: {
    syncId,
    version,
    engine: { gameVersion: version, inviteCode: null, members: [{ userId: 'one', isOnline: true }], rewindTargets: {} },
    game: { items },
  },
  actions: { add: [{ op: 'add', path: '/items/-', value: 'x' }] },
});
const change = (version: number, overrides: Partial<EnvelopeDelta> = {}): EnvelopeDelta => ({
  syncId,
  version,
  enginePatch: [{ op: 'replace', path: '/gameVersion', value: version }],
  gamePatch: [{ op: 'add', path: '/items/-', value: 'x' }],
  actions: { add: [{ op: 'add', path: '/items/-', value: 'x' }] },
  ...overrides,
});
describe('withGameSession', () => {
  let store: InstanceType<typeof TestStore>;
  let events: Subject<MemberStateEvent>;
  let getState: ReturnType<typeof vi.fn<(known: unknown) => Observable<MemberSnapshot | null>>>;
  let execute: ReturnType<typeof vi.fn>;
  beforeEach(() => {
    events = new Subject();
    getState = vi.fn().mockReturnValue(of(snapshot(1)));
    execute = vi.fn().mockReturnValue(new Subject<boolean>());
    TestBed.configureTestingModule({
      providers: [
        TestStore,
        {
          provide: GameConnectionService,
          useValue: {
            memberStateEvents: events.asObservable(),
            connect: vi.fn(),
            disconnect: vi.fn(),
            getState,
            execute,
            setMembersCount: vi.fn().mockReturnValue(of(undefined)),
          },
        },
      ],
    });
    store = TestBed.inject(TestStore);
    store.connect('game');
  });
  const sync = () => {
    events.next({ kind: 'sync', reason: 'connect' });
  };
  const emit = (delta: EnvelopeDelta) => {
    events.next({ kind: 'change', change: delta });
  };
  it('should request an initial snapshot with a null hint', () => {
    sync();
    expect(getState).toHaveBeenCalledWith(null);
    expect(store.viewModel()?.items).toEqual([]);
  });
  it('should retain offers on null and clear them on an empty map', () => {
    sync();
    emit(change(2, { enginePatch: [], gamePatch: [], actions: null }));
    expect(store.availableActions()).toEqual(['add']);
    emit(change(3, { enginePatch: [{ op: 'replace', path: '/gameVersion', value: 2 }], actions: {} }));
    expect(store.availableActions()).toEqual([]);
  });
  it('should validate both candidate patches before changing either part', () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    sync();
    getState.mockReturnValue(new Subject<MemberSnapshot | null>());
    emit(change(2, { enginePatch: [{ op: 'replace', path: '/inviteCode', value: 'ABC' }], gamePatch: [{ op: 'replace', path: '/items', value: 4 }] }));
    expect(store.inviteCode()).toBeNull();
    expect(store.viewModel()?.items).toEqual([]);
    expect(getState).toHaveBeenLastCalledWith({ syncId, version: 1, gameVersion: 1 });
  });
  it('should keep the preview across an engine-only event and clear it on a game commit', () => {
    const answer = new Subject<boolean>();
    execute.mockReturnValue(answer);
    sync();
    store.choose('add');
    emit(change(2, { enginePatch: [{ op: 'replace', path: '/inviteCode', value: 'ABC' }], gamePatch: [], actions: null }));
    expect(store.viewModel()?.items).toEqual(['x']);
    expect(store.availableActions()).toEqual([]);
    emit(change(3, { enginePatch: [{ op: 'replace', path: '/gameVersion', value: 2 }] }));
    expect(store.viewModel()?.items).toEqual(['x']);
    expect(store.availableActions()).toEqual([]);
    answer.next(true);
    expect(store.availableActions()).toEqual(['add']);
  });
  it('should drop a refused preview and never replay it', () => {
    const answer = new Subject<boolean>();
    execute.mockReturnValue(answer);
    sync();
    store.choose('add');
    answer.next(false);
    expect(store.viewModel()?.items).toEqual([]);
    expect(execute).toHaveBeenCalledOnce();
  });
  it('should buffer changes until the snapshot arrives', () => {
    const request = new Subject<MemberSnapshot | null>();
    getState.mockReturnValue(request);
    sync();
    emit(change(2));
    request.next(snapshot(1));
    expect(store.viewModel()?.items).toEqual(['x']);
  });
  it('should ignore duplicates and request a snapshot on a gap', () => {
    sync();
    emit(change(1));
    expect(store.viewModel()?.items).toEqual([]);
    getState.mockReturnValue(of(snapshot(3, ['a'])));
    emit(change(3));
    expect(store.viewModel()?.items).toEqual(['a']);
  });
  it('should fence a superseded snapshot', () => {
    const first = new Subject<MemberSnapshot | null>();
    const second = new Subject<MemberSnapshot | null>();
    getState.mockReturnValueOnce(first).mockReturnValueOnce(second);
    sync();
    sync();
    second.next(snapshot(2, ['new']));
    first.next(snapshot(1, ['old']));
    expect(store.viewModel()?.items).toEqual(['new']);
  });
  it('should keep an accepted preview until the game commit arrives', () => {
    const answer = new Subject<boolean>();
    execute.mockReturnValue(answer);
    sync();
    store.choose('add');
    answer.next(true);
    expect(store.viewModel()?.items).toEqual(['x']);
    expect(store.availableActions()).toEqual([]);
    emit(change(2));
    expect(store.viewModel()?.items).toEqual(['x']);
    expect(store.availableActions()).toEqual(['add']);
  });
  it('should ignore a late answer after a commit and a subsequent action', () => {
    const first = new Subject<boolean>();
    const second = new Subject<boolean>();
    execute.mockReturnValueOnce(first).mockReturnValueOnce(second);
    sync();
    store.choose('add');
    emit(change(2));
    expect(() => {
      store.choose('add');
    }).toThrow();
    first.next(true);
    store.choose('add');
    first.next(false);
    expect(store.viewModel()?.items).toEqual(['x', 'x']);
    expect(store.availableActions()).toEqual([]);
  });
  it('should ignore a stale snapshot', () => {
    getState.mockReturnValueOnce(of(snapshot(2, ['new']))).mockReturnValueOnce(of(snapshot(1, ['old'])));
    sync();
    sync();
    expect(store.viewModel()?.items).toEqual(['new']);
  });
  it('should resync an unknown generation and ignore the retired one', () => {
    const nextId = '00000000-0000-7000-8000-000000000002';
    sync();
    const next = snapshot(2, ['new']);
    next.envelope.syncId = nextId;
    getState.mockReturnValue(of(next));
    emit(change(2, { syncId: nextId }));
    expect(store.viewModel()?.items).toEqual(['new']);
    emit(change(3));
    expect(store.viewModel()?.items).toEqual(['new']);
    expect(getState).toHaveBeenCalledTimes(2);
  });
  it('should retry synchronization after a failed snapshot', () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    sync();
    getState.mockReturnValueOnce(throwError(() => new Error('offline'))).mockReturnValueOnce(of(snapshot(2, ['restored'])));
    sync();
    emit(change(2));
    expect(store.viewModel()?.items).toEqual(['restored']);
    expect(getState).toHaveBeenCalledTimes(3);
  });
  it.each([
    { enginePatch: [{ op: 'replace' as const, path: '/gameVersion', value: 0 }], gamePatch: [], actions: null },
    { enginePatch: [{ op: 'replace' as const, path: '/gameVersion', value: 3 }], gamePatch: [], actions: {} },
    { enginePatch: [], gamePatch: [{ op: 'add' as const, path: '/items/-', value: 'bad' }], actions: null },
    { enginePatch: [], gamePatch: [], actions: {} },
  ])('should reject invalid durable version transitions atomically', invalid => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    sync();
    getState.mockReturnValue(new Subject<MemberSnapshot | null>());
    emit(change(2, invalid));
    expect(store.viewModel()?.items).toEqual([]);
    expect(store.inviteCode()).toBeNull();
    expect(getState).toHaveBeenLastCalledWith({ syncId, version: 1, gameVersion: 1 });
  });
  it('should bound retries for an unreconciled buffered event and recover on fresh input', () => {
    const nextId = '00000000-0000-7000-8000-000000000002';
    sync();
    getState.mockReturnValue(of(snapshot(1)));
    emit(change(2, { syncId: nextId }));
    expect(getState).toHaveBeenCalledTimes(3);
    expect(store.viewModel()?.items).toEqual([]);
    const next = snapshot(2, ['recovered']);
    next.envelope.syncId = nextId;
    getState.mockReturnValue(of(next));
    emit(change(3, { syncId: nextId }));
    expect(store.viewModel()?.items).toEqual(['recovered', 'x']);
  });
  it('should fetch one authoritative snapshot when an accepted action has no game event', () => {
    vi.useFakeTimers();
    try {
      const answer = new Subject<boolean>();
      const request = new Subject<MemberSnapshot | null>();
      execute.mockReturnValue(answer);
      sync();
      store.choose('add');
      answer.next(true);
      getState.mockReturnValue(request);
      vi.advanceTimersByTime(2000);
      expect(getState).toHaveBeenCalledTimes(2);
      expect(getState).toHaveBeenLastCalledWith({ syncId, version: 1, gameVersion: 1 });
      expect(store.availableActions()).toEqual([]);
      request.next(snapshot(2, ['x']));
      expect(store.viewModel()?.items).toEqual(['x']);
      expect(store.availableActions()).toEqual(['add']);
      vi.advanceTimersByTime(10000);
      expect(getState).toHaveBeenCalledTimes(2);
      expect(execute).toHaveBeenCalledOnce();
    } finally {
      vi.useRealTimers();
    }
  });
  it('should cancel the accepted action fallback when a game event arrives', () => {
    vi.useFakeTimers();
    try {
      const answer = new Subject<boolean>();
      execute.mockReturnValue(answer);
      sync();
      store.choose('add');
      answer.next(true);
      emit(change(2));
      vi.advanceTimersByTime(5000);
      expect(getState).toHaveBeenCalledOnce();
      expect(store.availableActions()).toEqual(['add']);
    } finally {
      vi.useRealTimers();
    }
  });
  it('should keep choices blocked during reset and fence the old action response', () => {
    const answer = new Subject<boolean>();
    const request = new Subject<MemberSnapshot | null>();
    execute.mockReturnValue(answer);
    sync();
    store.choose('add');
    getState.mockReturnValue(request);
    events.next({ kind: 'sync', reason: 'reset' });
    expect(store.availableActions()).toEqual([]);
    expect(() => {
      store.choose('add');
    }).toThrow();
    answer.next(true);
    request.next(snapshot(2, ['confirmed']));
    expect(store.viewModel()?.items).toEqual(['confirmed']);
    expect(store.availableActions()).toEqual(['add']);
    expect(execute).toHaveBeenCalledOnce();
  });
  it('should keep choices blocked after a stale or failed snapshot until recovery', () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    getState
      .mockReturnValueOnce(of(snapshot(2)))
      .mockReturnValueOnce(of(snapshot(1)))
      .mockReturnValueOnce(throwError(() => new Error('offline')))
      .mockReturnValueOnce(of(snapshot(3)));
    sync();
    sync();
    expect(store.availableActions()).toEqual([]);
    sync();
    expect(store.availableActions()).toEqual([]);
    sync();
    expect(store.availableActions()).toEqual(['add']);
  });
  it('should suspend choices and cancel a pending action on reconnect', () => {
    const answer = new Subject<boolean>();
    execute.mockReturnValue(answer);
    sync();
    store.choose('add');
    events.next({ kind: 'suspend' });
    answer.next(true);
    expect(store.availableActions()).toEqual([]);
    getState.mockReturnValue(of(snapshot(2)));
    events.next({ kind: 'sync', reason: 'reconnect' });
    expect(store.availableActions()).toEqual(['add']);
  });
});

import { provideZonelessChangeDetection, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { InputManagerService } from '@core/input-manager.service';
import { GameConnectionService, GameConnectionState, GameMember, MemberSnapshot, MemberStateEvent } from '@features/games/session/game-connection.service';
import { getTranslocoModule } from '@testing/transloco.testing';
import { NEVER, of, Subject } from 'rxjs';
import { vi } from 'vitest';
import { FixtureGameComponent } from './fixture-game.component';
import { FixtureView } from './state/fixture-view.model';

const view: FixtureView = {
  shared: 3,
  revealed: null,
  ownSecret: 7,
  actingPlayers: [],
  round: 1,
  turnOwnerId: 'user-1',
  actionsRemaining: 3,
  delegatedPlayerId: null,
  scores: {},
  others: { 'user-2': 'Positive' },
  journal: [
    { key: 'fixture.revealed', parameters: { value: 4 } },
    { key: 'fixture.unknown', parameters: {} },
  ],
};

const offered: MemberSnapshot['actions'] = {
  'shared:inc': [{ op: 'replace', path: '/shared', value: 4 }],
  reveal: [{ op: 'replace', path: '/revealed', value: 1 }],
};

const memberState = (memberView: FixtureView, actions: MemberSnapshot['actions'] = {}) => ({ view: memberView, actions });
type TestEvent =
  | { kind: 'reset'; state: ReturnType<typeof memberState> | null }
  | { kind: 'change'; change: { version: number; viewPatch: import('rfc6902').Operation[]; actions: MemberSnapshot['actions'] } };
const syncId = '00000000-0000-7000-8000-000000000001';

describe('FixtureGameComponent', () => {
  let fixture: ComponentFixture<FixtureGameComponent>;
  let events: Subject<MemberStateEvent>;
  let snapshot: MemberSnapshot | null;
  let state: ReturnType<typeof signal<GameConnectionState>>;
  let inviteCode: ReturnType<typeof signal<string | null>>;
  let connect: ReturnType<typeof vi.fn>;
  let disconnect: ReturnType<typeof vi.fn>;
  let members: ReturnType<typeof vi.fn>;
  let setMembersCount: ReturnType<typeof vi.fn>;
  let execute: ReturnType<typeof vi.fn>;
  let registerGlobal: ReturnType<typeof vi.fn>;

  const element = (testId: string) => (fixture.nativeElement as HTMLElement).querySelector(`[data-testId=${testId}]`);
  const text = (testId: string) => element(testId)?.textContent.trim();
  const has = (testId: string) => element(testId) !== null;

  const emit = async (event: TestEvent) => {
    if (event.kind === 'reset') {
      snapshot =
        event.state === null
          ? null
          : {
              envelope: {
                syncId,
                version: 1,
                game: event.state.view,
                engine: {
                  gameVersion: 1,
                  inviteCode: inviteCode(),
                  members: [{ userId: 'self', isOnline: true }, ...Object.keys(event.state.view.others).map(userId => ({ userId, isOnline: true }))],
                  rewind: { targets: [], proposal: null },
                },
              },
              actions: event.state.actions,
            };
      events.next({ kind: 'sync', reason: 'connect' });
    } else {
      events.next({
        kind: 'change',
        change: {
          syncId,
          version: event.change.version,
          enginePatch: [
            { op: 'replace', path: '/gameVersion', value: event.change.version },
            ...(event.change.viewPatch.some(patch => patch.path === '/others/user-3')
              ? [{ op: 'add' as const, path: '/members/-', value: { userId: 'user-3', isOnline: true } }]
              : []),
          ],
          gamePatch: event.change.viewPatch,
          actions: event.change.actions,
        },
      });
    }
    await fixture.whenStable();
  };

  beforeEach(async () => {
    events = new Subject<MemberStateEvent>();
    snapshot = null;
    state = signal<GameConnectionState>({ status: 'connected' });
    inviteCode = signal<string | null>(null);
    connect = vi.fn();
    disconnect = vi.fn();
    registerGlobal = vi.fn();
    execute = vi.fn().mockReturnValue(NEVER);
    setMembersCount = vi.fn().mockReturnValue(of(undefined));
    members = vi.fn().mockReturnValue(of<GameMember[]>([{ userId: 'user-2', userName: 'Roland', isAnonymous: false }]));

    await TestBed.configureTestingModule({
      imports: [FixtureGameComponent, getTranslocoModule()],
      providers: [
        provideZonelessChangeDetection(),
        {
          provide: GameConnectionService,
          useValue: { state, connect, disconnect, execute, members, setMembersCount, getState: () => of(snapshot), memberStateEvents: events.asObservable() },
        },
        { provide: InputManagerService, useValue: { registerGlobal } },
      ],
    }).compileComponents();

    fixture = TestBed.createComponent(FixtureGameComponent);
    fixture.componentRef.setInput('id', 'game-1');
    await fixture.whenStable();
  });

  it('should connect to the game and register the cancel handler', () => {
    expect(connect).toHaveBeenCalledWith('game-1');
    expect(registerGlobal).toHaveBeenCalledWith(expect.objectContaining({ cancel: expect.any(Function) as unknown }));
  });

  it('should disconnect when destroyed', () => {
    fixture.destroy();

    expect(disconnect).toHaveBeenCalled();
  });

  it('should show the loading state before any state arrives', () => {
    expect(has('loading')).toBe(true);
  });

  it('should show the rejected state', async () => {
    state.set({ status: 'disconnected', reason: 'server_rejected' });
    await fixture.whenStable();

    expect(has('rejected')).toBe(true);
    expect(has('loading')).toBe(false);
  });

  it('should show the network error state', async () => {
    state.set({ status: 'disconnected', reason: 'network_error' });
    await fixture.whenStable();

    expect(has('network-error')).toBe(true);
  });

  it('should show the empty state when the game has no state', async () => {
    await emit({ kind: 'reset', state: null });

    expect(has('empty')).toBe(true);
  });

  it('should show the shared counter, the own secret and no revealed value', async () => {
    await emit({ kind: 'reset', state: memberState(view) });

    expect(text('shared')).toBe('3');
    expect(text('own-secret')).toBe('7');
    expect(text('revealed')).toBe('None yet');
  });

  it('should show a revealed value of zero', async () => {
    await emit({ kind: 'reset', state: memberState({ ...view, revealed: 0 }) });

    expect(text('revealed')).toBe('0');
  });

  it('should label another member by name with their sign', async () => {
    await emit({ kind: 'reset', state: memberState(view) });

    expect(text('other-label')).toBe('Roland');
    expect(text('other-sign')).toBe('Positive');
    expect(members).toHaveBeenCalledWith();
  });

  it('should fall back to the anonymous label when the member has no name', async () => {
    members.mockReturnValue(of<GameMember[]>([{ userId: 'user-2', userName: null, isAnonymous: true }]));

    await emit({ kind: 'reset', state: memberState(view) });

    expect(text('other-label')).toBe('Anonymous');
  });

  it('should refetch the names when a member joins', async () => {
    await emit({ kind: 'reset', state: memberState(view) });

    await emit({ kind: 'change', change: { version: 2, viewPatch: [{ op: 'add', path: '/others/user-3', value: 'Zero' }], actions: {} } });

    expect(members).toHaveBeenCalledTimes(2);
  });

  it('should reload the names when the connection resumes', async () => {
    await emit({ kind: 'reset', state: memberState(view) });
    state.set({ status: 'connecting' });
    await fixture.whenStable();
    members.mockReturnValue(of<GameMember[]>([{ userId: 'user-2', userName: 'Daisy', isAnonymous: false }]));

    state.set({ status: 'connected' });
    await fixture.whenStable();

    expect(members).toHaveBeenCalledTimes(2);
    expect(text('other-label')).toBe('Daisy');
  });

  it('should retain the loaded names when only the member key order changes', async () => {
    // given
    await emit({ kind: 'reset', state: memberState({ ...view, others: { 'user-2': 'Positive', 'user-3': 'Zero' } }) });

    // when
    await emit({ kind: 'reset', state: memberState({ ...view, others: { 'user-3': 'Zero', 'user-2': 'Positive' } }) });

    // then
    expect(members).toHaveBeenCalledTimes(1);
    expect(members).toHaveBeenCalledWith();
  });

  it('should keep showing the known names while the members reload after a join', async () => {
    await emit({ kind: 'reset', state: memberState(view) });
    members.mockReturnValue(NEVER);

    void emit({ kind: 'change', change: { version: 2, viewPatch: [{ op: 'add', path: '/others/user-3', value: 'Zero' }], actions: {} } });
    TestBed.tick();

    const labels = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('[data-testId=other-label]')).map(label => label.textContent.trim());
    expect(labels).toEqual(['Roland', 'Anonymous']);
  });

  it('should say so when alone at the table', async () => {
    await emit({ kind: 'reset', state: memberState({ ...view, others: {} }) });

    expect(has('alone')).toBe(true);
  });

  it('should render journal entries newest first from their key', async () => {
    await emit({ kind: 'reset', state: memberState(view) });

    const entries = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('[data-testId=journal-entry]')).map(entry => entry.textContent.trim());
    expect(entries).toEqual(['fixture.unknown', 'Revealed 4']);
  });

  it('should say so when the journal is empty', async () => {
    await emit({ kind: 'reset', state: memberState({ ...view, journal: [] }) });

    expect(has('journal-empty')).toBe(true);
  });

  it('should update the view when a change arrives', async () => {
    await emit({ kind: 'reset', state: memberState(view) });

    await emit({ kind: 'change', change: { version: 2, viewPatch: [{ op: 'replace', path: '/shared', value: 9 }], actions: {} } });

    expect(text('shared')).toBe('9');
  });

  describe('clearance code', () => {
    it('should show the code when the connection holds one', async () => {
      inviteCode.set('K7M2QX');
      await emit({ kind: 'reset', state: memberState(view) });

      expect(text('invite-code')).toBe('Clearance code K7M2QX');
    });

    it('should show nothing when there is no code', async () => {
      await emit({ kind: 'reset', state: memberState(view) });

      expect(has('invite-code')).toBe(false);
    });
  });

  describe('seats', () => {
    it('should open one seat beyond the current members', async () => {
      // given
      await emit({ kind: 'reset', state: memberState(view) });

      // when
      (element('open-seat') as HTMLButtonElement).click();

      // then
      expect(setMembersCount).toHaveBeenCalledWith(3, { syncId, version: 1, gameVersion: 1 });
    });

    it('should close the open seats down to the current members', async () => {
      // given
      inviteCode.set('K7M2QX');
      await emit({ kind: 'reset', state: memberState(view) });

      // when
      (element('close-seats') as HTMLButtonElement).click();

      // then
      expect(setMembersCount).toHaveBeenCalledWith(2, { syncId, version: 1, gameVersion: 1 });
      expect(has('open-seat')).toBe(false);
    });

    it('should disable the seat button while the change is in flight', async () => {
      // given
      setMembersCount.mockReturnValue(NEVER);
      await emit({ kind: 'reset', state: memberState(view) });

      // when
      (element('open-seat') as HTMLButtonElement).click();
      await fixture.whenStable();

      // then
      expect((element('open-seat') as HTMLButtonElement).disabled).toBe(true);
    });
  });

  describe('actions', () => {
    const button = (testId: string) => element(testId) as HTMLButtonElement;

    it('should enable only the buttons whose action is offered', async () => {
      await emit({ kind: 'reset', state: memberState(view, offered) });

      expect(button('shared-inc').disabled).toBe(false);
      expect(button('reveal').disabled).toBe(false);
      expect(button('shared-dec').disabled).toBe(true);
      expect(button('secret-dec').disabled).toBe(true);
      expect(button('secret-inc').disabled).toBe(true);
    });

    it('should change the view before the server answers when a button is clicked', async () => {
      await emit({ kind: 'reset', state: memberState(view, offered) });

      button('shared-inc').click();
      await fixture.whenStable();

      expect(execute).toHaveBeenCalledWith('shared:inc', { syncId, version: 1, gameVersion: 1 });
      expect(text('shared')).toBe('4');
    });

    it('should disable every button while a choice is pending', async () => {
      await emit({ kind: 'reset', state: memberState(view, offered) });

      button('shared-inc').click();
      await fixture.whenStable();

      expect(['shared-dec', 'shared-inc', 'secret-dec', 'secret-inc', 'reveal'].every(testId => button(testId).disabled)).toBe(true);
    });
  });

  describe('turn line', () => {
    it('should say it is your move when actions are offered', async () => {
      await emit({ kind: 'reset', state: memberState(view, offered) });

      expect(text('turn')).toBe('Your move');
    });

    it('should name the other members who are acting', async () => {
      await emit({ kind: 'reset', state: memberState({ ...view, actingPlayers: ['user-2'] }) });

      expect(text('turn')).toBe('Waiting for Roland');
    });

    it('should say the game is resolving when nobody is acting', async () => {
      await emit({ kind: 'reset', state: memberState(view) });

      expect(text('turn')).toBe('Resolving…');
    });
  });
});

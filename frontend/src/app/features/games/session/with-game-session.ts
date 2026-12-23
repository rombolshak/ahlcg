import { computed, inject } from '@angular/core';
import Bugsnag from '@bugsnag/js';
import { applyJsonPatch } from '@core/apply-json-patch';
import { patchState, signalStoreFeature, withComputed, withMethods, withState } from '@ngrx/signals';
import { ArkErrors } from 'arktype';
import { Operation } from 'rfc6902';
import { Observable, Subscription, throwError } from 'rxjs';
import { engineState, EngineState, EnvelopeDelta, GameConnectionService, KnownState, MemberSnapshot } from './game-connection.service';

const ACTION_SYNC_DELAY_MS = 2000;
const SNAPSHOT_RETRY_DELAY_MS = 1000;
const SNAPSHOT_RETRIES = 2;

interface PendingAction {
  committedVersion: number | null;
}

interface GameSessionState<TView> {
  status: 'loading' | 'empty' | 'ready';
  viewModel: TView | null;
  _known: KnownState | null;
  _engine: EngineState | null;
  _confirmedView: TView | null;
  _offeredActions: Record<string, Operation[]>;
  _pendingAction: PendingAction | null;
  _syncing: boolean;
}

export function withGameSession<TView>(viewSchema: (data: unknown) => TView | ArkErrors) {
  const validateView = (view: unknown): TView => {
    const validated = viewSchema(view);
    if (validated instanceof ArkErrors) return validated.throw();
    return validated;
  };
  const validateEngine = (engine: unknown): EngineState => {
    const validated = engineState(engine);
    if (validated instanceof ArkErrors) return validated.throw();
    return validated;
  };
  return signalStoreFeature(
    withState<GameSessionState<TView>>({
      status: 'loading',
      viewModel: null,
      _known: null,
      _engine: null,
      _confirmedView: null,
      _offeredActions: {},
      _pendingAction: null,
      _syncing: true,
    }),
    withComputed(store => ({
      availableActions: computed(() => (!store._syncing() && store._pendingAction() === null ? Object.keys(store._offeredActions()) : [])),
      holdsActions: computed(() => Object.keys(store._offeredActions()).length > 0),
      inviteCode: computed(() => store._engine()?.inviteCode ?? null),
      members: computed(() => store._engine()?.members ?? []),
    })),
    withMethods(store => {
      const connection = inject(GameConnectionService);
      let eventsSubscription: Subscription | undefined;
      let snapshotSubscription: Subscription | undefined;
      let executeSubscription: Subscription | undefined;
      let actionTimer: ReturnType<typeof setTimeout> | undefined;
      let retryTimer: ReturnType<typeof setTimeout> | undefined;
      let syncing = false;
      let needsSync = false;
      let requiredGameVersion = 0;
      let buffer: EnvelopeDelta[] = [];
      const retired = new Set<string>();
      const cancelActionTimer = (): void => {
        clearTimeout(actionTimer);
        actionTimer = undefined;
      };
      const drop = (): void => {
        cancelActionTimer();
        executeSubscription?.unsubscribe();
        executeSubscription = undefined;
        patchState(store, { _pendingAction: null, viewModel: store._confirmedView() });
      };
      const install = (snapshot: MemberSnapshot | null): boolean => {
        drop();
        if (snapshot === null) {
          requiredGameVersion = 0;
          patchState(store, { status: 'empty', viewModel: null, _known: null, _engine: null, _confirmedView: null, _offeredActions: {} });
          return true;
        }
        const { envelope, actions } = snapshot;
        const view = validateView(envelope.game);
        const engine = validateEngine(envelope.engine);
        if (engine.gameVersion < requiredGameVersion) return false;
        const previous = store._known();
        if (
          previous &&
          ((previous.syncId === envelope.syncId && previous.version > envelope.version) ||
            previous.gameVersion > engine.gameVersion ||
            retired.has(envelope.syncId))
        )
          return false;
        if (previous?.syncId !== undefined && previous.syncId !== envelope.syncId) retired.add(previous.syncId);
        requiredGameVersion = 0;
        patchState(store, {
          status: 'ready',
          viewModel: view,
          _known: { syncId: envelope.syncId, version: envelope.version, gameVersion: engine.gameVersion },
          _engine: engine,
          _confirmedView: view,
          _offeredActions: actions,
        });
        return true;
      };
      const sync = (
        reason: 'connect' | 'reconnect' | 'reset' | 'gap' | 'invalid' | 'timeout' | 'action',
        retryBuffered = 1,
        retries = SNAPSHOT_RETRIES,
      ): void => {
        clearTimeout(retryTimer);
        retryTimer = undefined;
        if (Bugsnag.isStarted()) Bugsnag.leaveBreadcrumb('Game synchronization requested', { reason });
        syncing = true;
        needsSync = true;
        snapshotSubscription?.unsubscribe();
        drop();
        patchState(store, { _syncing: true });
        const retry = (): void => {
          syncing = false;
          if (retries > 0)
            retryTimer = setTimeout(() => {
              sync(reason, retryBuffered, retries - 1);
            }, SNAPSHOT_RETRY_DELAY_MS);
        };
        const known = store._known();
        const hint = known && known.gameVersion < requiredGameVersion ? { ...known, gameVersion: requiredGameVersion } : known;
        snapshotSubscription = connection.getState(hint).subscribe({
          next: snapshot => {
            try {
              const installed = install(snapshot);
              if (!installed) {
                buffer = [];
                retry();
                return;
              }
              patchState(store, { _syncing: false });
              if (Bugsnag.isStarted()) Bugsnag.leaveBreadcrumb('Game snapshot installed', { outcome: snapshot === null ? 'empty' : 'ready' });
              needsSync = false;
              syncing = false;
              const pending = buffer.toSorted((a, b) => a.version - b.version);
              buffer = [];
              if (snapshot !== null) for (const change of pending) receive(change, retryBuffered);
            } catch (error) {
              console.error('Could not install game state', error);
              retry();
            }
          },
          error: (error: unknown) => {
            console.error('Could not load game state', error);
            retry();
          },
        });
      };
      const receive = (change: EnvelopeDelta, retryBuffered = 2): void => {
        if (syncing) {
          buffer.push(change);
          return;
        }
        const known = store._known();
        if (retired.has(change.syncId)) return;
        if (needsSync) {
          buffer.push(change);
          sync('gap');
          return;
        }
        if (change.syncId !== known?.syncId || change.version > known.version + 1) {
          if (retryBuffered > 0) {
            buffer.push(change);
            sync('gap', retryBuffered - 1);
          }
          return;
        }
        if (change.version <= known.version) return;
        const engine = store._engine();
        const view = store._confirmedView();
        if (!engine || view === null) {
          sync('gap');
          return;
        }
        try {
          const nextEngine = validateEngine(applyJsonPatch(engine, change.enginePatch));
          const nextView = validateView(applyJsonPatch(view, change.gamePatch));
          const gameChanged = change.actions !== null;
          if (nextEngine.gameVersion !== known.gameVersion + (gameChanged ? 1 : 0) || (!gameChanged && change.gamePatch.length > 0)) {
            throw new Error('Invalid game version progression');
          }
          const pending = store._pendingAction();
          patchState(store, {
            _known: { syncId: change.syncId, version: change.version, gameVersion: nextEngine.gameVersion },
            _engine: nextEngine,
            _confirmedView: nextView,
            _offeredActions: change.actions ?? store._offeredActions(),
            ...(pending === null || gameChanged ? { viewModel: nextView } : {}),
          });
          const committedVersion = pending?.committedVersion;
          if (typeof committedVersion === 'number' && nextEngine.gameVersion >= committedVersion) sync('action');
        } catch (error) {
          console.error('Could not apply game change', error);
          sync('invalid');
        }
      };
      return {
        connect(gameId: string): void {
          eventsSubscription?.unsubscribe();
          snapshotSubscription?.unsubscribe();
          clearTimeout(retryTimer);
          drop();
          retired.clear();
          buffer = [];
          syncing = false;
          needsSync = false;
          requiredGameVersion = 0;
          patchState(store, {
            status: 'loading',
            viewModel: null,
            _known: null,
            _engine: null,
            _confirmedView: null,
            _offeredActions: {},
            _pendingAction: null,
            _syncing: true,
          });
          eventsSubscription = connection.memberStateEvents.subscribe(event => {
            if (event.kind === 'sync') sync(event.reason);
            else if (event.kind === 'suspend') {
              snapshotSubscription?.unsubscribe();
              clearTimeout(retryTimer);
              syncing = false;
              needsSync = true;
              drop();
              patchState(store, { _syncing: true });
            } else receive(event.change);
          });
          connection.connect(gameId);
        },
        disconnect(): void {
          eventsSubscription?.unsubscribe();
          snapshotSubscription?.unsubscribe();
          clearTimeout(retryTimer);
          connection.disconnect();
          drop();
          requiredGameVersion = 0;
          patchState(store, { _syncing: true });
        },
        setMembersCount(count: number): Observable<void> {
          const known = store._known();
          return known ? connection.setMembersCount(count, known) : throwError(() => new Error('Cannot change members without confirmed state.'));
        },
        choose(actionId: string): void {
          if (store._syncing() || store._pendingAction() !== null) throw new Error('Cannot choose an action while another is pending');
          const view = store._confirmedView();
          const known = store._known();
          const patch = store._offeredActions()[actionId];
          if (view === null || known === null || patch === undefined) throw new Error(`Action ${actionId} is not available`);
          patchState(store, { viewModel: validateView(applyJsonPatch(view, patch)), _pendingAction: { committedVersion: null } });
          executeSubscription = connection.execute(actionId, known).subscribe({
            next: committedVersion => {
              if (store._pendingAction() === null) return;
              if (committedVersion === -1) {
                drop();
                return;
              }
              requiredGameVersion = committedVersion;
              if ((store._known()?.gameVersion ?? 0) >= committedVersion) {
                sync('action');
                return;
              }
              patchState(store, { _pendingAction: { committedVersion } });
              actionTimer = setTimeout(() => {
                sync('timeout');
              }, ACTION_SYNC_DELAY_MS);
            },
            error: (error: unknown) => {
              drop();
              console.error('Could not execute action', error);
            },
          });
        },
      };
    }),
  );
}

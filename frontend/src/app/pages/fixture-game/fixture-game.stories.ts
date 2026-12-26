import { signal } from '@angular/core';
import { GameConnectionService, MemberSnapshot } from '@features/games/session/game-connection.service';
import { Meta, moduleMetadata, StoryObj } from '@storybook/angular-vite';
import { NEVER, of } from 'rxjs';
import { FixtureGameComponent } from './fixture-game.component';
import { FixtureView } from './state/fixture-view.model';

const view: FixtureView = {
  shared: 3,
  revealed: 4,
  ownSecret: 7,
  actingPlayers: [],
  round: 1,
  turnOwnerId: 'user-1',
  actionsRemaining: 3,
  delegatedPlayerId: null,
  scores: {},
  others: { 'user-2': 'Positive', 'user-3': 'Negative' },
  journal: [
    { key: 'fixture.revealed', parameters: { value: 2 } },
    { key: 'fixture.revealed', parameters: { value: 4 } },
  ],
};
const offeredActions: MemberSnapshot['actions'] = {
  'shared:dec': [{ op: 'replace', path: '/shared', value: 2 }],
  'shared:inc': [{ op: 'replace', path: '/shared', value: 4 }],
  'secret:dec': [{ op: 'replace', path: '/ownSecret', value: 6 }],
  'secret:inc': [{ op: 'replace', path: '/ownSecret', value: 8 }],
  reveal: [{ op: 'replace', path: '/revealed', value: 5 }],
};
const snapshot = (game: FixtureView, actions: MemberSnapshot['actions'] = {}, inviteCode: string | null = null): MemberSnapshot => ({
  envelope: {
    syncId: '00000000-0000-7000-8000-000000000001',
    version: 1,
    engine: {
      gameVersion: 1,
      inviteCode,
      members: [
        { userId: 'user-1', isOnline: true },
        { userId: 'user-2', isOnline: true },
        { userId: 'user-3', isOnline: false },
      ],
      rewind: { targets: [], proposal: null },
    },
    game,
  },
  actions,
});
const withState = (state: MemberSnapshot | null | undefined) =>
  moduleMetadata({
    providers: [
      {
        provide: GameConnectionService,
        useValue: {
          state: signal({ status: 'connected' }),
          connect: () => undefined,
          disconnect: () => undefined,
          execute: () => NEVER,
          memberStateEvents: state === undefined ? NEVER : of({ kind: 'sync', reason: 'connect' }),
          getState: () => of(state),
          members: () =>
            of([
              { userId: 'user-2', userName: 'Roland', isAnonymous: false },
              { userId: 'user-3', userName: null, isAnonymous: true },
            ]),
          setMembersCount: () => of(undefined),
        },
      },
    ],
  });
const meta: Meta<FixtureGameComponent> = { component: FixtureGameComponent, args: { id: 'game-1' }, parameters: { layout: 'fullscreen' } };
export default meta;
type Story = StoryObj<FixtureGameComponent>;
export const Ready: Story = { decorators: [withState(snapshot(view))] };
export const WithClearanceCode: Story = { decorators: [withState(snapshot(view, {}, 'K7M2QX'))] };
export const YourMove: Story = { decorators: [withState(snapshot(view, offeredActions))] };
export const Waiting: Story = { decorators: [withState(snapshot({ ...view, actingPlayers: ['user-2', 'user-3'] }))] };
export const Empty: Story = { decorators: [withState(null)] };
// Chromatic pauses the infinite skeleton animation at its first frame.
export const Loading: Story = { parameters: { chromatic: { pauseAnimationAtEnd: false } }, decorators: [withState(undefined)] };

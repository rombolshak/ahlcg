# API Reference

**The OpenAPI document is the reference, not this file.** Routes, request and response shapes, status codes and per-endpoint semantics live in `/openapi/v1.json` (browsable at `/scalar/v1`, both Development only), generated from `backend/Tablier/Auth/AuthEndpoints.cs` and `backend/Tablier/Games/GameEndpoints.cs`. An endpoint is documented by its `.WithDescription()` and `.Produces()` calls; if something about a route is missing or wrong, fix it there, not here.

This file holds only what the spec cannot carry.

## Reaching the API

Two route groups: `/auth` (`app.MapGroup("auth")`, tagged `Auth`) and `/games` (`app.MapGroup("games")`, tagged `Games`). From the frontend dev server the same routes are reached under an `/api` prefix — `/api/auth/*`, `/api/games` — see [architecture.md](../architecture.md).

## Routes that deliberately do not exist

`AddIdentityApiEndpoints<AppUser>()` is called for its services, but `MapIdentityApi()` is **not** — the stock Identity routes (`/register`, `/login`, `/refresh`, `/confirmEmail`, …) are absent by choice. The spec shows what exists; only this file can tell you what was left out on purpose.

## Error bodies are not uniform

Auth endpoints return `IdentityResult` (`{ succeeded, errors: [{ code, description }] }`) on `400`, **not** RFC 7807 ProblemDetails. `GameEndpoints.CreateGame` returns a `ValidationProblem` (RFC 7807) instead. `AddProblemDetails()` is registered and covers unhandled exceptions and framework-generated responses. Do not write a client that assumes one error envelope across the API.

## SignalR: /game

Not part of the OpenAPI document — SignalR hubs never are, which is why the hub is described here rather than in a route description.

**A connection is bound to one game, named in the query string:** `/game?gameId={guid}`. There is no join method — `OnConnectedAsync` reads the parameter, and `OnDisconnectedAsync` reads the same one to know which game it is leaving. A client that opts into SignalR's automatic reconnect gets session re-entry for free, because it reconnects to the same URL — no separate join call. Opting in is still the client's job; nothing here makes a dropped connection come back on its own.

Authenticated with the same session cookie as the endpoints; anonymous accounts qualify once signed in.

**Connecting is what starts a game.** The first member to connect creates the session; from that moment the game is running. There is no separate "started" flag anywhere, and nothing in the hub knows or asks what is being played — whether a connected member may act or only watch is game state, decided game-side.

**Membership is the admission gate.** On every connect, including automatic reconnect, the engine checks the authenticated user's `GameMember` row under the private game gate. A refused caller joins neither the session nor either group. A game that does not exist takes the same path, so the answer leaks nothing about whether it does. Later game commands check the in-memory admission for the server-bound `(gameId, userId, connectionId)` under the same gate. Roster lookup and member mutations also check the caller against persisted membership; the client supplies neither the caller identity nor a game id in method arguments.

**`Exit(NotAMember)` is also sent mid-session.** After committing removal, the engine attempts `Exit` while the removed member's transport is live, then makes one pass over their tabs under the game gate to revoke admission, remove presence and clean both group memberships. Failed `Exit` delivery does not skip group cleanup; a failed group removal aborts that connection. See [removal and revocation](backend.md#the-step-loop).

**A turned-away caller is sent `Exit(NotAMember)` on a best-effort basis and is always aborted**, even if sending `Exit` fails. Delivery is not guaranteed: the client may observe only the close. SignalR completes its handshake before `OnConnectedAsync` decides admission, so a resolved `start()` does not prove membership. The client stops on `Exit` and records `server_rejected`; a close without that message is treated as `network_error`.

A missing or unparseable `gameId`, or a missing user id, still throws `HubException` — those are client bugs rather than answers about membership. An unauthenticated caller is different again: `[Authorize]` rejects it at negotiate, so `start()` itself fails there.

**Server → client messages are an interface, not strings.** `GameHub` is a `Hub<IGameClient>`, so every broadcast is a method call the compiler checks — there are no message-name constants to drift. **SignalR takes the wire name from the interface method verbatim, so these names are PascalCase**, and renaming a method on `IGameClient` is a breaking wire change even though nothing in C# will complain.

| Direction | Message | Payload |
| --- | --- | --- |
| Client → server | `Ping()` | returns a UTC timestamp |
| Client → server | `GetState(knownState?)` | returns `MemberSnapshot(Envelope, Actions)` or `null` for an unadmitted connection or caller absent from the rules state |
| Client → server | `GetMembers()` | returns identities ordered by join time with `userId`, nullable `userName` and `isAnonymous`, or `null` when admission or persisted membership fails |
| Client → server | `RemoveMember(userId, knownState)` | returns `null` on success or an absent target, `NotAMember` for failed admission/membership, or `LastMember` when removal would empty the game |
| Client → server | `SetMemberCount(count, knownState)` | returns `null` on success, `NotAMember` for failed admission/membership, `BelowMemberCount` below the roster size, or `OutsideAllowedRange` outside module capacity limits |
| Client → server | `Execute(action, knownState)` | returns the positive durable game version of the committed player step or `-1` for definite refusal. Infrastructure faults fail the invocation |
| Client → server | `RequestRewind(checkpointId, knownState)` | returns `true` for an accepted proposal or committed rewind, `false` for definite refusal. Infrastructure or unverified commit faults fail the invocation |
| Client → server | `AnswerRewind(proposalId, approve, knownState)` | returns `true` for an accepted answer, including an eligible repeated approval, or committed rewind; `false` for definite refusal. Infrastructure or unverified commit faults fail the invocation |
| Server → client | `Exit` | an `ExitReason` sent to a refused caller or every live tab of a removed member. Stop the connection |
| Server → client | `EnvelopeChanged` | per-member `EnvelopeDelta(SyncId, Version, EnginePatch, GamePatch, Actions)` |
| Server → client | `ResetRequired` | requests a full `GetState` synchronization |

**Self-removal can close the caller before the invocation completes.** The removal is durable before `Exit` is attempted. `GameConnectionService` stops on that message, so its `removeMember` observable may error because the connection closed despite a committed removal. An invocation error therefore does not establish that removal failed. Removing another member keeps the caller connected and uses the result described above.

**`GetState` returns a complete member snapshot.** Its envelope has `SyncId`, `Version`, `Engine` and `Game`. `Game` is the recipient view. `Engine` exposes `GameVersion`, `InviteCode`, ordered nullable-ID/presence `Members` and grouped `Rewind`. On the wire, `engine.rewind` contains `targets: [{ checkpointId, version }]` and nullable `proposal`. A proposal exposes `id`, `sourceGameVersion`, `requesterId`, `destination: { checkpointId, version }`, `requiredVoterIds`, `approvedVoterIds`, `status` (`pending`, `rewound`, `rejected` or `invalidated`) and nullable `rejectedByUserId`. Its opening time remains server-only. Names come from `GetMembers`, and caller identity comes from auth. The accompanying `Actions` map contains preview patches rooted at inner `Game`. Hub JSON uses camelCase fields and string enums. Missing required history fails cold reconstruction.

**Rewind consent uses the admitted, server-bound caller.** Requests select a reachable positive checkpoint or reserved `undo` target at the current durable game version. A pending proposal refuses a new request before actor lookup. Required voters are all distinct actors in the active interval after the destination. The requester is included and preapproved only if they acted in that interval. All required approvals commit the rewind immediately, including when there are no required voters. Required voters can approve or reject, and the requester can cancel a pending proposal with `approve: false` even when absent from the voter list. Ordinary play remains available; a later committed player, automatic or membership step invalidates a pending proposal. The envelope retains one proposal, including its terminal status, until replaced or lost with the cache. See [the step loop](backend.md#the-step-loop) for persistence and recovery boundaries.

**Commands carry confirmed `KnownState`.** It contains `SyncId`, envelope `Version` and durable `GameVersion`. Revisions compare within a generation and durable versions compare across generations. UUIDv7 identifies a generation. A healthy cache hit returns the stored envelope directly with zero SQL. Newer client evidence, cache loss, read failure or explicit invalidation triggers authoritative reconstruction with a new generation.

**Deltas patch the two inner parts separately.** `EnginePatch` and `GamePatch` are non-null RFC 6902 arrays relative to inner `Engine` and `Game`, with `[]` for no change. `Actions: null` retains offers and `{}` clears them. Every game commit refreshes offers. Engine-only updates advance the envelope revision while retaining `GameVersion`. Membership, capacity, invite and presence changes use this same stream.

**Engine operations hold a private per-game gate through publication.** An action must be currently offered. A refused append invalidates the cache and requests a reset without replaying the command. An admitted `GetState` resumes pending automatic steps under the gate, committing and publishing each separately before returning a playable committed snapshot. An advancement conflict or fault invalidates the cache, requests a reset and fails that snapshot invocation. A committed `Execute` still returns its player-step version if later automatic continuation fails. See [failure boundaries](backend.md#the-step-loop).

**A hub method that answers the caller returns its answer; it does not push one.** `Ping()` is `Task<DateTime>`, so the client gets it as the result of `invoke('Ping')`. Pushing the answer through `IGameClient` instead would look equivalent and is not: a push carries no correlation id, so a client with two calls in flight cannot tell which reply belongs to which, and every caller has to register and tear down a handler. Keep request/response on the return value and reserve `IGameClient` for messages the server sends unprompted.

**`ExitReason` and `MemberCommandRefusal` cross the wire as strings** (`"NotAMember"`), not numbers. That is not SignalR's default — `AddSignalR()` in `AddTablier()` registers a `JsonStringEnumConverter` on the hub's payload serializer to get it. Drop that converter and every enum silently becomes an integer, which no client reading `"NotAMember"` will match.

The game group, named by game ID, carries reset requests. Per-member groups named `{gameId}:{userId}` carry private envelope deltas and removal `Exit`. New members receive `ResetRequired` to pull their first full snapshot.

**Presence reflects the first and last tab.** The first connection and last disconnection change the member slot. Additional tabs leave envelope presence unchanged.

**Disconnecting an admitted connection writes that member's `GameMember.LastPlayedAt`**, and nothing else in the backend writes it after creation. That is what makes it the last moment you were at the table rather than the moment you opened the app, and it is what orders the active games in `GET /games/recent` and picks the one `GET /games/latest` returns. Completed games are ordered by `Game.CompletedAt` instead.

**Sessions are in-memory and are not persisted** — see [backend.md](backend.md#signalr) for why, and for the single-replica ceiling that follows.

The frontend client is `GameConnectionService` (`features/games/session/game-connection.service.ts`). It connects through **`/api/game?gameId=…`**, not `/game`: the hub path collides with the SPA's own `/game/:id` route, and the dev proxy already rewrites `^/api` → `` . That entry carries `ws: true`, without which the websocket upgrade is not proxied and SignalR quietly falls back to long polling.

`GameConnectionService` validates wire payloads and emits synchronization, suspension and delta events through `memberStateEvents`. `withGameSession` owns snapshot requests, buffering, ordering, validation and optimistic reconciliation. See [Routed game session](../frontend/state-store.md#routed-game-session).

## Development endpoints

Development environment only, and outside the `/auth` and `/games` groups:

| Path | |
| --- | --- |
| `/openapi/v1.json` | OpenAPI document |
| `/scalar/v1` | Scalar API explorer |
| `/health` | Readiness (all health checks) |
| `/alive` | Liveness (checks tagged `live`) |

`MapDefaultEndpoints()` returns early outside Development, so the health endpoints are genuinely absent in other environments.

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
| Client → server | `GetState()` | returns `MemberState` — the version, the member's view and, per offered action, the patch it would apply to that view — or `null` |
| Client → server | `GetMembers()` | returns members ordered by join time, with `userId`, nullable `userName`, `isAnonymous` and `isOnline`, or `null` when the connection is not admitted or its caller is absent from the persisted roster |
| Client → server | `RemoveMember(userId)` | removes a member, including the caller; returns `null` on success or an already absent target, `NotAMember` when not admitted or absent from the persisted roster, or `LastMember` when removal would empty the game |
| Client → server | `SetMemberCount(count)` | sets intended capacity; returns `null` on success, `NotAMember` when not admitted or absent from the persisted roster, or `BelowMemberCount` when below the current roster size |
| Client → server | `Execute(action)` | returns the version the caller's step was committed at, once it and any steps the server advanced after it were sent, or `null` if it was not applied |
| Server → client | `Exit` | an `ExitReason`, sent to a refused caller or every live tab of a removed member — stop the connection and do not reconnect |
| Server → client | `MemberConnected` | to every member of the game: the user id |
| Server → client | `MemberDisconnected` | to every member of the game: the user id |
| Server → client | `InviteCodeChanged` | to every member of the game: the session's invite code, or `null` while no seat is open. Sent after every sync or rotation of the code, connecting included, so a client gets the current code right after it connects. Unversioned: the code is session data, never part of the state |
| Server → client | `StateChanged` | to each member separately: a `StateChange` — the version, the member's `ViewPatch` and their new action patches, either possibly empty; one per committed version. A member who joins in that version does not get it: their first view comes from `GetState` |

**Self-removal can close the caller before the invocation completes.** The removal is durable before `Exit` is attempted. `GameConnectionService` stops on that message, so its `removeMember` observable may error because the connection closed despite a committed removal. An invocation error therefore does not establish that removal failed. Removing another member keeps the caller connected and uses the result described above.

**`GetState` is the pull that resumes a game.** A client calls it after connecting and again whenever it sees a version skip in `StateChanged`. It loads the server envelope with persisted head/capacity guards, rebuilding from history when needed. Cold loads use SQL membership for envelope slots and preserve the rules roster from persisted history. The wire serves the caller's projected member view. It returns `null` for a connection that is not admitted or a caller who is not in the state. Missing required history fails the invocation. Patches are RFC 6902 against the member's own view, and views are serialised with the hub's payload options, so enums are strings.

**`Execute` is validated by action id, not by version.** An action is accepted when it is among the caller's currently offered ones; another member's step advancing the version does not reject it. A refused append is retried from a fresh load, up to three times, then `null`. Steps no member can take are advanced by the server and each emits its own `StateChanged`.

After the admission check, action validation uses persisted state without a fresh membership query. Reloading state repairs version gaps but does not reliably resume interrupted automatic steps. Publication can fail after a committed mutation. See [the engine's failure boundaries](backend.md#the-step-loop).

**Engine operations hold a private per-game gate through publication.** This orders their steps within one API service provider. Clients still use event versions to detect gaps and call `GetState`.

**A hub method that answers the caller returns its answer; it does not push one.** `Ping()` is `Task<DateTime>`, so the client gets it as the result of `invoke('Ping')`. Pushing the answer through `IGameClient` instead would look equivalent and is not: a push carries no correlation id, so a client with two calls in flight cannot tell which reply belongs to which, and every caller has to register and tear down a handler. Keep request/response on the return value and reserve `IGameClient` for messages the server sends unprompted.

**`ExitReason` and `MemberCommandRefusal` cross the wire as strings** (`"NotAMember"`), not numbers. That is not SignalR's default — `AddSignalR()` in `AddTablier()` registers a `JsonStringEnumConverter` on the hub's payload serializer to get it. Drop that converter and every enum silently becomes an integer, which no client reading `"NotAMember"` will match.

One group per game, named by the game id. Both presence broadcasts go to the whole group, so a member receives their own `MemberConnected` too. A second group per member, `{gameId}:{userId}`, carries `StateChanged`, since each member's diff is different.

**The broadcasts are per member, not per connection.** A member with two tabs open produces one `MemberConnected` when the first arrives and one `MemberDisconnected` when the last goes — closing one tab does not announce them offline while they are still present in the other.

**Disconnecting an admitted connection writes that member's `GameMember.LastPlayedAt`**, and nothing else in the backend writes it after creation. That is what makes it the last moment you were at the table rather than the moment you opened the app, and it is what orders the active games in `GET /games/recent` and picks the one `GET /games/latest` returns. Completed games are ordered by `Game.CompletedAt` instead.

**Sessions are in-memory and are not persisted** — see [backend.md](backend.md#signalr) for why, and for the single-replica ceiling that follows.

The frontend client is `GameConnectionService` (`features/games/session/game-connection.service.ts`). It connects through **`/api/game?gameId=…`**, not `/game`: the hub path collides with the SPA's own `/game/:id` route, and the dev proxy already rewrites `^/api` → `` . That entry carries `ws: true`, without which the websocket upgrade is not proxied and SignalR quietly falls back to long polling.

It carries game state without knowing its shape: `memberStateEvents` emits `reset` (the `GetState` answer, possibly `null`, after the start and after every automatic reconnect) and `change` (a `StateChanged`). A `StateChanged` is held while a `GetState` is in flight, dropped when its version is at or below the last known, emitted when it is the next one, and otherwise triggers another `GetState`. The view stays `unknown` and the patches are RFC 6902 operations; the consumer interprets them.

## Development endpoints

Development environment only, and outside the `/auth` and `/games` groups:

| Path | |
| --- | --- |
| `/openapi/v1.json` | OpenAPI document |
| `/scalar/v1` | Scalar API explorer |
| `/health` | Readiness (all health checks) |
| `/alive` | Liveness (checks tagged `live`) |

`MapDefaultEndpoints()` returns early outside Development, so the health endpoints are genuinely absent in other environments.

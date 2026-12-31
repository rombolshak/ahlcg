# Security

## Current posture

Everything below is what the code actually does today.

**Sessions** — ASP.NET Identity with cookie authentication. `AddTablier()`:

```csharp
options.ExpireTimeSpan = TimeSpan.FromDays(90);
options.SlidingExpiration = true;
options.Cookie.HttpOnly = true;
options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
options.Cookie.SameSite = SameSiteMode.Lax;
```

`SecurePolicy = Always` means the cookie is only sent over HTTPS. The frontend never reads or handles the cookie; there is no token storage anywhere in the client.

**Authorization** — opt-in per route via `.RequireAuthorization()`; `GameHub` is `[Authorize]`. Anonymous and permanent accounts use the same membership model. Game endpoints and hub connection admission read `GameMember` rows; `Game.OwnerId` records provenance and grants no access. Every connect or reconnect checks SQL membership under the engine's game gate. Later game commands check admission for the server-bound game, user and connection ids under that same gate. Roster lookup, member mutations and rewind commands also check persisted membership; `GetState` and `Execute` do not repeat that SQL check. Rewind source and destination rules rosters must match persisted member IDs, and the serializable rewind append locks and rechecks those membership rows before restoring state. Engine removal commits roster, capacity and irreversible history together, then revokes every tab before state publication; queued commands from those tabs are refused. Anonymous account deletion invalidates affected owned and joined game envelopes under their mutation gates, revokes the retired identity's admissions and presence, and removes its connections from both SignalR groups. Remaining members receive a reset request. Account data transfer and the treatment of retired identities in rules history remain tracked in [#819](https://github.com/rombolshak/ahlcg/issues/819). See [backend.md](backend.md#the-step-loop).

**Password handling** — entirely ASP.NET Identity (hashing, verification, complexity defaults). No custom crypto.

**Brute force** — `SignIn` verifies passwords with `SignInManager.CheckPasswordSignInAsync(..., lockoutOnFailure: true)`, so failed attempts count against Identity's lockout. No `IdentityOptions.Lockout` is configured, so the defaults stand: 5 attempts, 5-minute lockout, enabled for new users. `SignIn` also sets `LockoutEnabled` explicitly on the accounts it creates and on anonymous accounts it upgrades — the upgrade path needs it because `AllowedForNewUsers` only applies at `CreateAsync`, and that row already exists. Wrong-password and locked-out responses both use `403`. This does not hide account existence: unknown emails take the account-creation or upgrade branch and can return success or validation errors.

This covers guessing an existing password. Account *creation* is throttled separately, below.

**Transport** — no `UseHttpsRedirection()`, no HSTS. Fine for localhost; not for production.

**CORS** — not configured. Works because the SPA and API are same-origin through the dev proxy. Cross-origin hosting will fail until a policy with `AllowCredentials()` is added.

**CSRF** — mitigated only by `SameSite=Lax`. No antiforgery tokens; `AddAntiforgery` is not registered.

**Secrets in the repo** — the Bugsnag browser API key is hardcoded in `frontend/src/app/app.config.ts`. That is deliberate: browser error-reporting keys are public by design. No other secrets are committed. Local backend secrets belong in user-secrets (`dotnet user-secrets`), CI secrets in GitHub repository secrets (`SONAR_TOKEN`, `CHROMATIC_PROJECT_TOKEN`).

**Health and docs endpoints** — `/health`, `/alive`, `/openapi/v1.json`, and `/scalar/v1` are all gated on `IsDevelopment()`, so they are absent elsewhere.

**Known gap** — `SignIn` deletes the anonymous account when signing in to an existing email (`// TODO transfer all data to the linked account`). `ApplicationDbContext` cascades owner deletion to owned games, then to all their memberships, steps and snapshots: collaborators lose those games too. Memberships in games owned by others are also deleted. `AnonymousAccountDeletion` shares a per-user gate with creation, joining, connection admission and target-member removal. It collects owned, joined and live-session game IDs before the attempt, then invalidates their cached envelopes, revokes the retired identity's connections and requests resets under each game gate. It is also used by anonymous logout. The other branch — unknown email while anonymous — upgrades the account in place and loses nothing.

**Unauthenticated account creation** — `POST /auth/signIn` creates a permanent account when the email is unknown and the caller is logged out, and `POST /auth/loginAnonymously` creates one on demand. Neither requires authorization, and neither has a CAPTCHA or email verification. Both are rate-limited, though: `AccountCreationLimiter` (`RateLimits.cs`) caps account creation at 5 per IP per 5-minute fixed window — configurable via `RateLimits:AccountCreation` — added so a session-scoped invite code (below) could not be brute-forced through disposable accounts. Signing in to an existing account, and upgrading an anonymous one in place, never go through this limiter; only the branches that mint a new `AppUser` do. Like `GameSessions`, the limiter is an in-process singleton, so it shares the same single-replica ceiling ([backend.md](backend.md#signalr)) — a second instance would give each replica its own budget.

**Join-code redemption** (`POST /games/join`, #527/#604) is rate-limited per account — 5 attempts per 5-minute window, via `RateLimits.JoinPolicy` — rather than per IP, because the account is what a guess is tested against many sessions with, and the IP limit above is what keeps accounts themselves scarce. This reverses an earlier decision (#456) that rate-limiting was unnecessary because a code's lifetime was minutes, bounded by an unassigned seat; a session-scoped code can now live as long as a sitting (hours), long enough for the original guarantee to no longer hold. An unknown, malformed, or expired-with-its-session code all return the same `404` with no distinguishing detail, so those refusals disclose the same information. See the route's OpenAPI description for its admission outcomes.

## Before deploying

Nothing in this repo deploys anything; there is no Dockerfile, pipeline, or environment config. If that changes, the following must be handled — none of it exists yet:

- [ ] HTTPS: `UseHttpsRedirection()` + `UseHsts()` outside Development, real certificate, TLS termination decided
- [ ] Data Protection key persistence to shared storage — without it, every API instance signs cookies with its own key and restarts log users out
- [ ] Connection string and any secrets sourced from the environment or a secret store, never from `appsettings.json`
- [ ] `ASPNETCORE_ENVIRONMENT=Production`, which already disables the developer exception page, OpenAPI, Scalar, and the health endpoints — confirm health checks are re-exposed on a private path if an orchestrator needs them
- [ ] CORS policy with explicit origins and `AllowCredentials()` if the SPA is not same-origin; if cross-origin, `SameSite=None` becomes necessary and antiforgery tokens become mandatory
- [ ] Rate limiting on the rest of `/auth/*` — account creation and `POST /games/join` are covered (above); signing in to an existing account relies only on Identity's lockout
- [ ] Forwarded headers (`UseForwardedHeaders` with `KnownProxies`/`KnownNetworks` set to the real proxy only) before any per-IP limit means anything — otherwise every client shares the proxy's address and one budget
- [ ] A distributed backplane for `AccountCreationLimiter` and `RateLimits.JoinPolicy`, or their per-replica limits multiply with replica count — same gap as `GameSessions`
- [ ] Verify no PII reaches framework logs or traces (application log lines carry ids only — [backend.md](backend.md#logging)); redact `Authorization` and `Set-Cookie` in OTel instrumentation

## Key files

- `backend/Tablier/TablierExtensions.cs` — Identity, cookie options, middleware order
- `backend/Tablier/Auth/AuthEndpoints.cs` — auth handlers
- `backend/Tablier/Auth/RateLimits.cs` — the join and account-creation limiters
- `backend/Tablier/Games/GameHub.cs` — hub authorization
- `backend/Ahlcg.ServiceDefaults/Extensions.cs` — OTel, health checks
- `frontend/src/app/app.config.ts` — Bugsnag key (public)

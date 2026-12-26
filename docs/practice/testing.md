# Testing

## Test tiers

**Rule 1 (placement).** A test belongs at the lowest tier that possesses the capability the assertion needs. Tiers are ordered by capability, not by scope or by what drives them.

**Rule 2 (non-duplication).** A tier asserts only what its added capability makes newly observable. If an assertion would pass unchanged one tier down, it belongs one tier down — without this, tiers silently converge and a slow suite re-asserts business logic at browser-startup cost.

| Tier | Adds | Runner | Owns |
| --- | --- | --- | --- |
| **F0** Frontend unit | — (pure TS + Angular DI) | vitest / happy-dom | logic, signals, store reducers, validation, pipes |
| **F1** Component | **geometry, focus, native element semantics** | Storybook `play` + Chromium | anything depending on layout |
| **F2** Frontend integration | **routing + app bootstrap + real network stack** | Playwright + `ng serve` | cross-route wiring, interceptors, providers |
| **F3** Visual | **pixels** | Chromatic | appearance only |
| **B0** Backend unit | — | xUnit + Moq | handler branching, pure history-summary transitions |
| **B1** Backend integration | **real Postgres, and the HTTP pipeline in front of it** | `AppFixture` | routing, middleware, DB constraints, transactions and bulk SQL |
| **E** End-to-end | **the browser↔API contract** | Aspire + Playwright | that the two halves agree |

### What happy-dom cannot observe

Rule 1 only works if you know what capability each tier actually adds. happy-dom implements the DOM API surface without a real layout engine or a real display: events dispatch and the tree mutates correctly, but anything that depends on actual rendering reads back as zero or as a no-op. A geometry assertion written against it does not fail — it **passes vacuously**, which is worse than having no test at all, because it looks like coverage.

Promote a test out of F0 once the assertion needs:

- **Real layout geometry.** `getBoundingClientRect()` returns all-zero in happy-dom. GSAP's `Flip.getState`/`Flip.from` (`frontend/src/app/pages/game-view/store/game-state.store.ts:115` and `:118`) and `@panzoom/panzoom` (`frontend/src/app/pages/game-view/play-area/play-area.component.ts:38`, which also reads `parent.offsetWidth`/`offsetHeight` at `:47`-`:48`) both depend on it.
- **Real focus and `:focus-visible`.** `frontend/src/app/ui/directives/focus-trap.directive.ts:11-12` (`input.focus(); input.select();`) needs a real focus target, not happy-dom's approximation. Contrast this with `frontend/src/app/core/list-navigation.ts`: it moves an "active index" through `linkedSignal`/`computed` state and never calls `focus()`, so it correctly stays at F0 — tracking an index is logic, not DOM.
- **Native `<dialog>` semantics.** `showModal()`, `.close()`, and the `.open` property (`frontend/src/app/core/dialog/dialog.component.ts:97`, `:119`, and `:105`/`:125`) are native browser behaviour happy-dom does not implement faithfully.
- **Real pointer or drag sequences.** E.g. the wheel-driven zoom in `play-area.component.ts:50` (`addEventListener('wheel', this.zoomArea.zoomWithWheel)`).

Not everything that touches an event needs this. happy-dom dispatches `KeyboardEvent`s correctly, and both `list-navigation.ts` and `isTextEntryElement` (`frontend/src/app/core/input-manager.service.ts:74`) only branch on event properties — no layout, no native focus — so they stay at F0.

### Naming: what is real, not what drives it

A tier is named for the capability that is genuinely present in it, not for the tool driving it. Playwright against a mocked server is still the frontend integration tier, not end-to-end — what makes a test E is a real API answering the request, not the presence of a real browser. The [Backend](#backend) section below draws the same line: a handler called directly with mocked `UserManager`/`SignInManager` is the unit tier however real its eventual Postgres call would be, and only a real database — `Ahlcg.ApiService.IntegrationTests`, normally over real HTTP — counts as integration.

**Coverage accounting:** F0/B0/B1 own line coverage — the existing lcov → Coveralls/Sonar path. F1/F2/E own capability coverage as a checklist instead: do **not** measure line coverage on them, because running the app in a real browser lights up code incidentally (imports, template bindings, lifecycle hooks) without asserting anything about it, which makes genuinely untested logic look covered.

## Frontend

Vitest through the `@angular/build:unit-test` builder, running in **happy-dom** — no browser, no web server.

Configuration:

- `angular.json` → `test` target: `coverage: true`, `tsConfig: tsconfig.spec.json`. Build options (assets, styles) are inherited from the build target.
- `tsconfig.spec.json` sets `"types": ["vitest/globals"]`, so `describe`/`it`/`expect`/`vi` need no imports.

Commands:

```bash
npm test        # === test:ci; single run, NOT watch mode
npm run test:ci # ng test --no-watch --no-progress
npx ng test --include='**/game-state.store.spec.ts'   # single spec
npx ng test --ui        # Vitest UI
npx ng test --inspect   # node inspector
```

Coverage lands in `frontend/coverage/ahlcg/` (lcov + HTML) and is consumed by Sonar (`sonar.javascript.lcov.reportPaths`). `*.spec.ts` and `*.stories.ts` are excluded from coverage.

### Component tests (F1)

Storybook stories run as tests in a real headless Chromium, via the `storybook` project in `frontend/vitest.config.ts` (`@storybook/addon-vitest` + `@vitest/browser-playwright`). Every story executes: ones with a `play` function assert against it, the rest run as smoke renders. Unlike happy-dom, geometry (`getBoundingClientRect`), focus, and native element semantics are real here instead of vacuously zero.

```bash
npm run test:component   # playwright install chromium && vitest --project=storybook --run
```

The first run downloads two Chromium builds (the full Chrome for Testing plus the headless shell) — a few hundred MB compressed, roughly 700 MB on disk; later runs no-op that check in well under a second. To debug: drop `--run` for watch mode, `--project=storybook` selects just this tier out of `vitest.config.ts`, and flipping `headless: false` in `vitest.config.ts` opens the browser so you can watch a `play` function run.

**Why it is not in `ci:all`:** `ci:all` is also what the husky pre-push hook runs (see [workflow.md](workflow.md)). Folding a browser suite into it would make every push depend on a locally installed Chromium binary and fail hard for anyone without one. `test:component` runs as its own CI step instead, and pre-push runtime is unchanged.

No coverage is collected for this tier — see the coverage-accounting rule above.

**Dialogs opened by `DialogService`:** it appends its own host to `document.body`, outside `canvasElement`, so `within(canvasElement)` cannot see what it opens. A story that needs one opens it for real — from `afterNextRender`, not `ngOnInit`/`ngAfterViewInit` — and queries it with `screen` or a direct `document.querySelectorAll('dialog')`; content that stays in the story's own template keeps `within(canvasElement)` as before. `frontend/src/app/features/settings/account/account.stories.ts` is the worked example.

Opening a dialog for real does **not** by itself justify F1: happy-dom runs `showModal()` and the rest of `DialogService.open()` fine (`dialog.service.spec.ts`), so a story earns its place only with an assertion that needs real layout or real focus, not merely a real dialog.

### Visual regression (F3)

The same story files are Chromatic's fixtures. One behaviour catches people out: **Chromatic pauses a CSS animation at the *end* of its cycle**, which is the right frame for a transition and a meaningless one for an infinite animation — a daisyUI `loading-spinner` has no end, so the captured frame is arbitrary and the story diffs against itself on every build.

Pin such a story to the first frame instead:

```typescript
export const Busy: Story = {
  parameters: {
    chromatic: { pauseAnimationAtEnd: false },
  },
  // …
};
```

Set it per story, not in `.storybook/preview.ts` — globally it would also pin finite transitions to their *pre*-animation frame, which is exactly the state their snapshot should not capture.

### Writing component specs

The pattern used throughout the codebase (`numeric-text.component.spec.ts` is representative):

```typescript
beforeEach(async () => {
  await TestBed.configureTestingModule({
    providers: [provideZonelessChangeDetection()],
    imports: [NumericTextComponent],
  }).compileComponents();

  fixture = TestBed.createComponent(NumericTextComponent);
  component = fixture.componentInstance;
  fixture.componentRef.setInput('value', 0);
  fixture.detectChanges();
});
```

Rules that follow from the codebase's own conventions:

- **Set inputs with `fixture.componentRef.setInput(name, value)`.** Signal inputs are read-only on the instance; direct assignment does not compile.
- **Always provide `provideZonelessChangeDetection()`.** The app is zoneless; without it change detection behaves differently than production.
- Use `TestBed.tick()` to flush effects and pending change detection.
- **`output()` is not an Observable.** `OutputEmitterRef` cannot go through `firstValueFrom`. Await an emission by wrapping the callback:
  ```typescript
  const emitted = new Promise<void>(resolve => {
    component.animationCompleted.subscribe(() => { resolve(); });
  });
  ```
- **No `done()` callbacks** — Vitest does not support them. Use `async`/`await`.
- HTTP: use `provideHttpClientTesting()` + `HttpTestingController`. `HttpClientTestingModule` is deprecated and unused here.
- Card-rendering specs need `provideHttpClient(withInterceptors([serveCardAssets]))`. `@testing/serve-card-assets` serves the card description JSONs from an in-memory map; without it `CardInfoService` issues real `fetch` calls and happy-dom fails with `ECONNREFUSED`. Add new card JSONs to that map when a spec needs them.
- Translations: `getTranslocoModule()` from `@testing/transloco.testing`.

Test names read as sentences: `it('should fire event after animation')`.

**Do not explain a test in comments inside its body.** Prose in a test body means either the product behaviour is surprising — which belongs in the production code or the test name — or the test is hard to read, which is fixed by naming the fixtures and splitting the case. The one accepted form is structural `// given` / `// when` / `// then` signposts. See [comments.md](comments.md#tests).

### Frontend gotchas

| Symptom | Cause |
| --- | --- |
| `ECONNREFUSED` to `/assets/...` | happy-dom has no web server; mock the request (see `serveCardAssets`) |
| "Unsafe call of an error typed value" on `vi` | Add an explicit `import { vi } from 'vitest';` to that spec |
| Input assignment does not compile | Use `componentRef.setInput` |
| Emission never resolves | `output()` is not an Observable |
| A resource still reads as loading after its stream emits | `TestBed.tick()` is synchronous; `rxResource` settles through a microtask. `await fixture.whenStable()` |

ESLint runs `strictTypeChecked` and the Vitest plugin on specs. `@types/jasmine` is absent; the unused `eslint-plugin-jasmine` dependency remains in `package.json`.

## Backend

xUnit + Moq engine and handler tests live in `backend/unit-tests/Tablier.Tests/`. Pure fixture B0 tests live in `backend/unit-tests/Ahlcg.Rules.Fixture.Tests/`, registered in `backend/Ahlcg.sln`. `FixtureStateProcessorTests` owns the turn/action/scoring/delegation/membership rule matrix, reveal barriers, deterministic draws, private-view projection and old-state rejection. Coverage uses `dotnet-coverage`, aggregated by `reportgenerator`; `backend/coverage.runsettings` includes `Ahlcg.Rules.Fixture.dll`.

**Coverage must be collected with `dotnet-coverage`, not coverlet.** The integration tests drive the API in a process DCP spawns; coverlet (`--collect:"XPlat Code Coverage"`) only instruments the test host, so it scored `Ahlcg.ApiService` at ~1.65% and showed `Program.cs` and every `Map*` method as untested. `dotnet-coverage` instruments the whole process tree. Scope and two silent-failure traps are documented in `backend/coverage.runsettings`.

```bash
cd backend
dotnet test
dotnet test --filter "FullyQualifiedName~AuthEndpointsTests"
dotnet-coverage collect --settings coverage.runsettings --output coverage.cobertura.xml --output-format cobertura -- dotnet test
```

Test names follow `{Method}_{Scenario}_{Expected}`:

```
LoginAnonymously_NotLoggedIn_CreatesAnonymousAccount
LoginAnonymously_LoggedIn_ReturnsBadRequest
LoginAnonymously_FailedToCreateUser_ReturnsBadRequest
```

At this tier, endpoints are tested by **calling the static handler directly** with mocked `UserManager` / `SignInManager` and a hand-built `ClaimsPrincipal` — no `WebApplicationFactory`, no Postgres. That also means the whole request pipeline (routing, auth middleware, model binding, endpoint filters) is skipped here; anything that depends on it belongs in the integration tier below. Assert on the typed result and verify the manager interactions:

```csharp
var result = await AuthEndpoints.LoginAnonymously(
    NotAuthenticatedPrincipal,
    userManager.Object,
    signInManager.Object,
    PermissiveLimiter(),
    NewHttpContext(),
    NullLogger<AppUser>.Instance
);

Assert.IsType<Ok>(result.Result);
userManager.Verify(m => m.CreateAsync(It.Is<AppUser>(p => p.IsAnonymous == true)));
```

This is why handlers return `Results<...>` rather than `IResult` — keep new handlers testable the same way. Shared mock factories (`GetMockUserManager`, `GetMockSignInManager`) and principals live at the bottom of `AuthEndpointsTests.cs`. `GameEndpointsTests` follows the same shape but backs `ApplicationDbContext` with EF's InMemory provider (a fresh database per test) instead of mocking it directly, since the handler under test uses it for real reads/writes.

### Integration tests

`backend/integration-tests/Ahlcg.ApiService.IntegrationTests` exists because EF's InMemory provider does not enforce unique indexes, so it cannot prove the `POST /games` idempotency behaviour (same key + same user → one row; same key + different users → two rows). Everything InMemory *can't* cover goes here instead, driven over real HTTP against the real app and real Postgres — not by calling handlers with mocks.

**Persistence contracts also need direct tests.** `GameHistory<TState>` is reached through game creation and hub methods, but its unique violations, repeatable-read transactions, historical reconstruction, irreversible/baseline barriers and caller-transaction tracking are tested directly with `AppFixture.CreateDbContext()`. `LiveHistoryTests` covers rewind state and metadata, nested restores, copied barriers through cleanup, concurrent writers, live actor ranges and invalid physical or live chains. Pure `RewindSummary` transitions and target derivation stay in B0's `RewindSummaryTests`; `RewindProposalTests` covers approvals, repeated votes, requester cancellation, rejection and terminal transitions. `GameHistoryMigrationTests` uses an isolated PostgreSQL schema to prove scalar checkpoint tags (including empty strings and nulls) migrate to arrays without changing configuration, snapshot JSON or patches. Downgrade refuses multiple tags rather than discarding them. InMemory cannot prove these behaviors. `GameMembershipTests` injects history-save and transaction-commit failures against PostgreSQL to prove join rollback, a single committed membership step after retry, reloaded capacity before admission, and reset requests after unverified join or removal commits. Removal coverage proves roster/capacity rollback, one irreversible step after commit retry, revocation after a lost commit acknowledgement, commit-before-Exit on self-removal, and lost-acknowledgement verification when another roster row disappears before verification. Shared history seeding and operations live in `Engine/History/Helpers/HistoryTestSetup.cs` and `HistoryTestCase.cs`. State factories live in `TestState.cs` and `LiveTestState.cs`, with the latter preserving randomness and journal data for rewind assertions.

**Envelope caching uses real Valkey in B1.** `Games/State/GameStateCacheTests` proves complete-envelope round trips, eviction, configurable expiration and rejection of missing required rules properties or null journal entries. `GameRewindTests` covers reconstruction, explicit invalidation after store-level rewind and zero-SQL warm loads. `GameMembershipTests` covers recovery after failed write/eviction, cache writes after commit and a single committed membership step despite cache failure or a lost acknowledgement. B0 `GameEngineTests` covers expiration after a read, incremental rewind summaries, recovery at the committed game version after cache/eviction/publication failures, ahead-hint verification with generation preservation or reconstruction, strict rules-capacity validation and application-scoped recovery.

**Rewind consent crosses both backend tiers.** B0 `GameEngineTests` proves pending-first refusal without actor reads and failed proposal-cache writes without acknowledgement or publication. `RewindProposalTests` covers requester inclusion and preapproval only when they acted, cancellation with or without requester voter membership, and cache round trips for all four proposal cases. B1 `GameStepLoopTests` drives `RequestRewind` and `AnswerRewind` over SignalR, covering immediate restoration, concurrent final approvals, cancellation races and ordinary-play invalidation. `GameRewindTests` covers persisted roster refusal, lost commit acknowledgements without replay, cache failures after commit, proposal loss on cache reconstruction, reset after an unverified commit, destination publication before automatic continuation and rewind metrics. It shares engine setup and failure injection with `GameMembershipTests` through `GameExecutionTestSetup`. `LiveHistoryTests` checks exact commit verification against canonical restore metadata and patch data. Frontend connection/session specs validate grouped proposal snapshots and patches.

**The step loop is driven end to end here** — real SignalR `GetState` and `Execute` calls and `EnvelopeChanged` delivery against the fixture rules module. `GameStepLoopTests` covers private snapshots, split root-relative patches, action-map semantics and atomic roster/invite/game publication. Its fixture seams prove a persisted initial checkpoint above zero, delegated actor provenance, turn-checkpoint state reconstruction, membership barrier invalidation and reveal-preview privacy; the rule matrix stays in fixture B0. `GameEngineTests` uses mocked history for refused appends and automatic-step failure paths, including reset plus invocation failure when snapshot advancement fails. Frontend connection/session specs cover generations, gaps, duplicate revisions, atomic patch validation, stale callbacks, action response orderings and the lost-delta snapshot fallback.

**`GameHub`'s connect/disconnect lifecycle is here for a harder reason: it cannot be tested at the unit tier at all.** The overrides read the game id via `HubCallerContext.GetHttpContext()`, and the `IHttpContextFeature` that backs it is not public API — it resolves from no reference assembly, even with `FrameworkReference Microsoft.AspNetCore.App`, while `IHttpRequestFeature` beside it resolves fine. So a fake `HubCallerContext` cannot carry an `HttpContext`, and the only way to run those methods is a real `HubConnection` against the running app (`Microsoft.AspNetCore.SignalR.Client`). Engine lifecycle decisions are unit-tested in `GameEngineTests`, including persisted-roster refusals, queued-command gating and disconnect persistence/notification failures; the real hub tests cover admission refusal, removal across tabs, roster identity/presence and rejected reconnects. After anonymous-member logout they verify `Exit`, refused reads and actions on the existing connection, a reset for the remaining member and a reconstructed roster without the deleted membership. A separate owner-logout regression warms a guest snapshot, deletes the anonymous owner and verifies that subsequent `GetState` from the guest fails after the game is cascade-deleted. The frontend connection spec covers self-removal invocation failure when `Exit` stops the transport. Handshake completion precedes the admission decision in `OnConnectedAsync` and does not prove membership — see [api.md](../backend/api.md#signalr-game).

A collection fixture (`AppFixture`, shared across the test class via `[Collection]`/`ICollectionFixture`) starts the app once:

- `DistributedApplicationTestingBuilder.CreateAsync<Projects.Ahlcg_AppHost>()`, with the `webfrontend`/`webfrontend-installer` resources (no Node in CI) and `pgadmin` (dev convenience only) removed from `builder.Resources` before building. `postgresdb`, `migrator`, and `apiservice` stay — running the real migrator is what proves the migration applies.
- `app.StartAsync()`, then `app.ResourceNotifications.WaitForResourceHealthyAsync("apiservice")`.
- The fixture pins `Tablier__GameHistoryCleanup__Interval` to 30 days on `apiservice`. The live cleanup job shares the tests' Postgres, so a short interval would delete rows under a running test.
- Tests get a fresh `HttpClient` per call (`AppFixture.CreateClient()`) with its own `CookieContainer`, and a fresh `ApplicationDbContext` (`AppFixture.CreateDbContext()`) for direct-DB assertions (e.g. counting rows for an idempotency key).

`ConfigureApplicationCookie` sets `SecurePolicy = Always`, and .NET's `CookieContainer` sends a `Secure` cookie only over HTTPS. The fixture uses the `https` endpoint from the launch profile selected in `AppHost.cs` through `AddDotnetProject`. CI runs `aspire certs trust` to create the development certificate Kestrel needs. The integration test client disables certificate validation because CI may only partially trust that certificate.

Requires a container runtime — Docker or Podman both work, since Aspire drives whichever DCP finds (real Postgres and Valkey containers are started for each test run). Runs via the same `dotnet test` as the unit tests; GitHub's `ubuntu-latest` runners provide Docker, so CI needs no extra setup, but this tier is slower than the InMemory-backed unit tests.

`AppFixtureBase` currently retains AppHost's PostgreSQL data-volume annotation, unlike the E2E runner below. Disposable database isolation has not been established for this fixture; do not assume stopping a test run deletes its data ([#755](https://github.com/rombolshak/ahlcg/issues/755)).

## End-to-end

`e2e/` (top level, not under `frontend/`) drives a real Chromium against the real Angular dev server, the real API, and real Postgres — all hosted by the existing AppHost with `webfrontend` left **in**. Contrast this with `AppFixture` above, which removes it because CI there has no Node; this tier is the one that needs it. `pgadmin` is removed, same as `AppFixture`, since it is dev convenience only.

`auth-lifecycle.spec.ts` covers the auth lifecycle end to end — anonymous sign-in, upgrade to a permanent account, sign-out, and sign-in with a wrong then a correct password — driven through the real UI against the real API and Postgres.

There is no corresponding game-flow E2E scenario covering creation, join, actions, reconnect and removal. Unit and backend integration coverage of individual seams does not establish that full browser-to-server flow ([#756](https://github.com/rombolshak/ahlcg/issues/756)).

**Two processes, because each half owns what it is good at.** Playwright owns the run (its CLI, HTML report, traces). A tiny console app, `e2e/apphost/Program.cs`, owns the app model, because `DistributedApplicationTestingBuilder` is the only way to mutate resources before start. `e2e/global-setup.ts` spawns it via `e2e/apphost.ts` and reads the dynamically-assigned `webfrontend` URL from its stdout (Aspire assigns the port, so nothing here hardcodes one); `e2e/global-teardown.ts` closes its stdin, which is the runner's shutdown signal — `Console.In.ReadLineAsync()` returns `null` on EOF, which falls through to `app`'s `DisposeAsync()`.

**Ephemeral Postgres, without touching `AppHost.cs`.** `WithDataVolume()` in `AppHost.cs` adds a `ContainerMountAnnotation` to the `postgresdb` resource so local dev keeps its data across restarts. A naive test run would share that same persistent volume, and a suite that creates real accounts would accumulate rows across runs and go flaky the second time the same identity is used — reusing one fixed test account would only paper over that, not fix it. `Program.cs` instead strips the `ContainerMountAnnotation` off `postgresdb` before `BuildAsync()`, so the container starts with no volume at all; the dev volume is never mounted, so it cannot be written to, and every run starts from an empty database.

**No HTTPS gymnastics.** The browser talks HTTP to the dev server, which proxies `/api/*` to the `apiservice`'s `http` endpoint (`proxy.conf.js`). Nothing in that chain carries a `Secure` cookie over a .NET `CookieContainer` — browsers apply a localhost exception for `Secure` cookies that `CookieContainer` does not — so the integration tier's `https` launch profile and `DangerousAcceptAnyServerCertificateValidator` have no counterpart here. `aspire certs trust` is still needed in CI, because `apiservice` binds its `https` launch profile regardless, and Kestrel will not start without a dev certificate.

```bash
cd e2e
npm ci
npx playwright install chromium
npm test
```

Requires a container runtime, same as the integration tier. No coverage is collected for this tier — see the coverage-accounting rule above; a real browser and a real dev-server compile light up code incidentally without asserting anything about it.

**Interactive runs, and attaching to a stack you are already running.** `npm run test:ui` opens Playwright's UI mode, which runs global setup itself before it lists any tests — so the whole stack boots once (~40s) and then stays up for the session, and re-running a spec after an edit hits the same live app. Editing a spec does not re-run global setup; a config change does, and Playwright tears the old AppHost down first.

Setting `E2E_BASE_URL` makes `global-setup.ts` skip the spawn and point at that URL instead, so the suite can drive an AppHost you started yourself — the fast loop when the API is under a debugger. Take the `webfrontend` port from the Aspire dashboard:

```powershell
cd backend/Ahlcg.AppHost; dotnet run     # separate terminal
cd e2e
$env:E2E_BASE_URL = 'http://localhost:PORT'
npm run test:ui
```

Attach mode waits 30s for that URL rather than the 5 minutes a cold `ng serve` compile needs, so a wrong port fails fast. Teardown does nothing to a stack it did not start.

`stopAppHost()` closes the runner's stdin and gives it 30s to call `DisposeAsync()` on its own, then escalates to `SIGTERM` and, after another 10s, `SIGKILL`. Either forced-kill path skips `DisposeAsync()` and can leave DCP containers running; clean them up with `podman ps` / `docker ps` and `rm` as usual.

## What is not tested

`/game/:id` renders the server's fixture view and lets a player choose actions on it, but no end-to-end scenario drives it: it is scaffolding until the Arkham board takes server state (#151). The Arkham board renders `@domain/testing/test-game-state`, a hardcoded fixture, and is unrouted. The main menu does call `POST /games` and `GET /games/latest`, and the Case files screen `GET /games/recent` and `GET /games/archive`, but only against a mocked `GamesService`; none is exercised end-to-end. Storybook stories do double duty: the same story files are the component tier's (F1) specs and Chromatic's visual-regression fixtures — F1 owns behaviour, Chromatic owns pixels.

# Development Workflow

## Shell

Development happens on **Windows**. Both PowerShell 5 (`powershell`) and PowerShell 7 (`pwsh`) are installed, and PowerShell is the shell to write scripts and one-off commands in.

Agents get a Git Bash tool as well, which means `sed`, `awk`, and heredocs technically run — reach for them anyway and you get quoting that behaves differently from every other command in this repo, paths that are `/d/sources/...` in one place and `D:\sources\...` in the next, and scripts nobody can re-run from a normal terminal. So:

- **Editing a file:** use the `Write`/`Edit` tools. Not `sed -i`, not a heredoc redirect.
- **Scripting anything:** PowerShell, in preference to Python, Node, or a shell script. `Get-Content`, `Set-Content`, `Select-String`, `ForEach-Object` cover what `cat`/`grep`/`awk` were reached for.
- **Multi-line strings:** a PowerShell here-string (`@"…"@`) or a file written with `Write`. Bash heredocs are not portable to the shell a human here actually uses.
- **Long text into a CLI:** always a temp file plus `--body-file`, never inline. This is why `/groom`, `/decompose`, `/redecompose`, and `/ship` all say so — backticks, quotes, and newlines do not survive argument quoting on Windows.

## Prerequisites

Use the stable .NET SDK selected by the root `global.json` (11.0.100 with patch roll-forward), Node.js 26 with npm (the CI version), and a running Docker or Podman container runtime. The checked-in Angular CLI dependency accepts Node `^22.22.3`, `^24.15.0` or `>=26.0.0`; use the CI version for reproducible results. Backend integration tests and E2E also start AppHost containers. See [testing.md](testing.md).

From the repository root, prepare a clone with PowerShell:

```powershell
dotnet tool restore
dotnet tool install --global Aspire.Cli --version 17.0.0
aspire certs trust --non-interactive
npm --prefix frontend ci
npm --prefix e2e ci
```

Skip the global tool installation if that version is already installed. Install E2E Chromium from `e2e/` with `npx playwright install chromium` before running that suite. AppHost supplies `ConnectionStrings:ahlcg` for PostgreSQL and `ConnectionStrings:cache` for Valkey/Redis, and runs migrations before starting the API. The Aspire CLI version above matches the CI setup; the root tool manifest supplies repository tools such as CSharpier.

## Running

**Everything (recommended)** — Postgres + PgAdmin + Valkey + migrator + API + frontend dev server:

```powershell
cd backend/Ahlcg.AppHost
aspire start --non-interactive
```

The Aspire dashboard opens on `https://localhost:17157` (or `http://localhost:15066`, per `Properties/launchSettings.json`). Container and service ports — including PgAdmin and Postgres — are assigned dynamically; take them from the dashboard, not from a doc.

**Frontend alone:**

```bash
cd frontend
npm ci
npm start        # http://localhost:4200
```

`proxy.conf.js` targets `process.env.services__apiservice__http__0`, which only Aspire sets. Outside Aspire, `/api/*` has no target: auth requests fail and the main menu shows the logged-out state, and `/game/:id` shows its connection-lost notice because there is no hub to connect to. This is expected, not a bug to fix.

**API alone** needs PostgreSQL and Valkey/Redis. From the repository root, set both connection names and apply migrations before starting it (replace the local values with your own):

```powershell
$env:ConnectionStrings__ahlcg = 'Host=localhost;Port=5432;Database=ahlcg;Username=postgres;Password=LOCAL_PASSWORD'
$env:ConnectionStrings__cache = 'localhost:6379'
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project backend/Ahlcg.Migrator
dotnet run --project backend/Ahlcg.ApiService --launch-profile https
```

Scalar API explorer: `/scalar/v1`. OpenAPI: `/openapi/v1.json`.

## Commands

### Frontend (`cd frontend`)

| Goal | Command |
| --- | --- |
| Dev server | `npm start` |
| Production build → `dist/ahlcg/` | `npm run build` |
| Tests (single run — there is no watch script) | `npm test` / `npm run test:ci` |
| Component tests (real Chromium) | `npm run test:component` |
| Everything CI runs | `npm run ci:all` (= `lint:all` + `test:ci` + `test:scripts`) — CI also runs `test:component` as a separate step; `ci:all` deliberately excludes it (see [testing.md](testing.md)) |
| All linters | `npm run lint:all` |
| Type check only | `npm run lint:tsc:all` (app + spec tsconfigs) |
| ESLint (+ dependency cycles) / Stylelint / cspell | `npm run lint` / `lint:style` / `lint:spelling` |
| Import cycles only | `npm run lint:deps` |
| Format check / fix | `npm run lint:format` / `npm run format` |
| Storybook | `npm run storybook` / `npm run build-storybook` |
| Translation coverage table (+ generate the enabled-language list) | `npm run lint:i18n` |
| Regenerate the enabled-language list only | `npm run i18n:langs` |
| Build-time script unit tests | `npm run test:scripts` |
| Capture translator screenshots from Storybook → `crowdin/screenshots/` | `npm run i18n:screenshots` (needs a current `build-storybook`) |
| Fill a downloaded context JSONL from the `en.context.json` files | `npm run i18n:context:fill -- ../crowdin-context.jsonl` |
| Everything Crowdin-side (screenshots, context, status) | the official CLI — `npx --prefix frontend crowdin …` |

`src/app/generated/available-langs.ts` is **generated and gitignored** — it carries each language's translation
coverage, and `app.config.ts` derives the enabled languages from it.

Exactly one module imports it — `app.config.ts` — and exactly one module imports *that*: `src/main.ts`. So the
consumers are the four commands that compile from `main.ts`: `start`, `build`, `watch`, and `lint:tsc:app` (whose
`tsconfig.app.json` lists `./src/main.ts` as its only entry). Those four have a `pre` hook calling `i18n:langs`;
`prepare` has one too, so `npm ci` produces the file before anything else runs. **`test:ci`, `lint:tsc:spec`,
`lint:deps` and Storybook deliberately have no hook** — verified by deleting the file and running each directly:
they pass, because nothing in the spec graph or Storybook's preview reaches `app.config.ts`. A spec that imports it
one day would need a hook added; nothing else would.

A fresh clone therefore needs no manual step. If you ever see `available-langs` missing, run `npm run i18n:langs`.

Coverage counts a string as translated only when it is present, non-blank, **and different from the English** —
Crowdin exports untranslated strings either as `""` or as the source text, and counting key presence alone would
report a wholly English locale as complete. The source language is exempt, being its own reference.

**Crowdin owns every locale file except `en.json`.** `crowdin.yml` at the repo root maps that one source file and
deliberately excludes the `cards/`, `traits/` and `campaigns/` subtrees. Both `CROWDIN_PROJECT_ID` (the numeric id,
not the slug) and `CROWDIN_PERSONAL_TOKEN` are read from the environment and must never be committed. Translations
arrive as pull requests Crowdin opens against `main`, so a hand-edit to a non-`en` locale will be overwritten on the
next sync. See [translating.md](copy/translating.md).

**Context is uploaded by CI, not by hand.** `.github/workflows/crowdin-context.yml` builds Storybook, captures
screenshots and pushes the `en.context.json` notes on every merge to `main` that touches an `en.json`, the notes, a
story or the scripts — and again nightly, because Crowdin pulls new strings on its own schedule and a push-triggered
run can upload a screenshot before the string it describes exists. Both uploads are idempotent, so the nightly pass
repairs that race. Run them locally only to see the result before merging.

`npm run lint` chains `lint:deps`, which cruises `src/` with dependency-cruiser (`.dependency-cruiser.mjs`) for
module- and folder-level import cycles. Both cycle rules use `severity: "error"`, so a cycle fails linting.

### Backend (`cd backend`)

| Goal | Command |
| --- | --- |
| Build | `dotnet build` |
| Test | `dotnet test` |
| Single test class | `dotnet test --filter "FullyQualifiedName~AuthEndpointsTests"` |
| Coverage | `dotnet-coverage collect --settings coverage.runsettings --output coverage.cobertura.xml --output-format cobertura -- dotnet test` (needs `dotnet tool install -g dotnet-coverage`) |
| Add migration | `dotnet ef migrations add {Name} --project Tablier.Data --startup-project Ahlcg.ApiService` |
| Format check / fix | `dotnet csharpier check .` / `dotnet csharpier format .` (after `dotnet tool restore`) |

`Directory.Build.props` sets `TreatWarningsAsErrors` for every project, so a warning fails the build. That includes the code-style rules in `backend/.editorconfig` (`EnforceCodeStyleInBuild`), the `Recommended` CA set and Meziantou.Analyzer. Rules that are switched off are listed in `.editorconfig` with the reason; change that file rather than suppressing a rule inline.

Layout is CSharpier's, through `CSharpier.MSBuild`. A local build reformats the files in place. When `CI=true`, which GitHub Actions sets, it only checks and fails on unformatted code. Migrations are excluded through `.csharpierignore`. Rider's own formatter disagrees with CSharpier, so install the CSharpier plugin and use it for reformat-on-save.

**A `///` comment on an endpoint handler becomes OpenAPI text.** `GenerateDocumentationFile` is on, which the unused-usings check (`IDE0005`) needs. The OpenAPI XML-comment generator then reads any `<summary>` in `Tablier` and writes it into the operation's summary. Rationale goes in `//`, and API prose goes in `.WithDescription()`.

### End-to-end (`cd e2e`)

| Goal | Command |
| --- | --- |
| Install browser (first run) | `npx playwright install chromium` |
| Run the suite | `npm test` |
| Headed, for debugging | `npm run test:headed` |
| Playwright UI mode | `npm run test:ui` |
| Against an AppHost you started | `$env:E2E_BASE_URL = 'http://localhost:PORT'` first, then any of the above |
| Type check | `npm run lint:tsc` |

Boots the full AppHost (including `webfrontend`) itself — nothing needs to be running first, unless `E2E_BASE_URL` says otherwise. See [testing.md](testing.md#end-to-end).

## Git hooks

Husky, installed from `frontend/package.json` (`"prepare": "husky"`); hook scripts live in `frontend/.husky/`.

**pre-commit** — if anything under `frontend/src` is staged, runs `npx lint-staged` in `frontend/`. Per `.lintstagedrc.json`, staged files get:

| Glob | Tool |
| --- | --- |
| `**/*.{js,ts,html,json}` | `eslint` |
| `**/*.{css,scss}` | `stylelint` |
| `**/*.{js,ts,css,scss,sh,html,md,json,yaml,yml}` | `prettier --write` |
| `*` | `cspell` |
| `**/*.ts` | `tsc-files --noEmit` |

If anything under `backend/` is staged, it also runs `dotnet csharpier format` on the staged `.cs`, `.csproj` and `.props` files and re-stages them. A partially staged file is re-staged whole.

**pre-push** — diffs the branch against its remote ref (falling back to `origin/main`) and runs `npm run ci:all` if `frontend/src` changed (which does not include `lint:i18n`; that runs only as CI's `i18n` job), `dotnet build -p:CSharpier_Check=true && dotnet test` if `backend/` changed. The check flag matters: without it the build would reformat files that are already committed and still pass. Runtime is unchanged by the component tier: `test:component` runs only in CI, not here, so pre-push never requires a locally installed Chromium binary (see [testing.md](testing.md)).

Do not bypass hooks with `--no-verify`. (`npm run shove` exists and does exactly that; it is a personal escape hatch, not a workflow.)

**Large changesets can blow the Windows command-line length limit.** `lint-staged` passes every staged path to each tool as arguments, so a commit touching enough files produces a command line longer than Windows accepts and the hook fails before any linting happens. The failure is about argument length, not code quality — it says nothing about whether the change is good.

The fix is to **split the commit into several smaller ones**, staged by area, until each is under the limit. It is not `--no-verify`: that skips the checks the size problem prevented from running, which is the opposite of what the situation calls for.

Commit subjects and PR titles use `area: what changed`, lowercase imperative wording, and no trailing period (`ux: add keyboard input manager`, `tests: migrate to vitest`). The area is free-form; this is not Conventional Commits. See `.claude/lib/stack-shipping.md` for submission and final PR title verification. Commit subjects have no hook enforcement: `@commitlint/config-conventional` is configured in `frontend/package.json`, but `frontend/.husky/` contains only `pre-commit` and `pre-push` — there is no `commit-msg` hook, so commitlint never runs.

## CI

`.github/workflows/ci.yml` runs on push and PR to `main`. `dorny/paths-filter` decides what runs:

- **backend** ← `backend/**`, `global.json`, `.github/workflows/backend.yml`
- **frontend** ← `frontend/src/**`, `frontend/*.json`, `.github/workflows/frontend.yml`
- **e2e** ← `backend/**`, `frontend/**`, `e2e/**`, `global.json`, `.github/workflows/e2e.yml`
- **chromatic** ← `frontend/src/**`, `frontend/public/assets/fonts/**`
- **i18n** ← `frontend/src/**/i18n/**`, `frontend/i18n-languages.json`, `frontend/scripts/i18n-langs.mjs`

The frontend, E2E and Chromatic filters exclude every file inside `i18n/` other than `en.json`, so a Crowdin translation PR runs only the `i18n` job (`npm run lint:i18n`). This exclusion also skips executable `scope.ts` files, a current coverage gap. Frontend filtering omits scripts, Storybook configuration and root JS/MJS/TS configuration; Chromatic filtering omits image assets; changes to `ci.yml` itself do not select downstream suites ([#753](https://github.com/rombolshak/ahlcg/issues/753)). The filter uses `predicate-quantifier: 'every'`; keep additions inside its brace include pattern so exclusions continue to work.

It calls the reusable `backend.yml` / `frontend.yml` / `e2e.yml`. The backend and frontend calls explicitly pass `SONAR_TOKEN`, which each reusable workflow declares as an optional input secret. Then a `coveralls` job posts `parallel-finished` with `carryforward: frontend,backend` — `e2e` does not report coverage, so it is not in that list. The same job then polls the commit statuses until Coveralls has judged the build against the thresholds set in its repo settings, and fails if either of its statuses fails: the overall one, whose context carries the event (`coverage/coveralls (pull_request)`), and `coverage/coveralls/patch`.

**The only required check is `ci-passed`** (plus Chromatic's `UI Tests`, below). A job a filter skips reports as passed, but a check that never runs blocks a merge forever, so the path-filtered jobs cannot be required themselves. `ci-passed` runs on `always()` and fails if any job it needs failed or was cancelled. A new job goes into its `needs`, or its failures will not block a merge.

**backend.yml** — uses the .NET 11 SDK selected by the root `global.json`, installs `dotnet-reportgenerator-globaltool`, `dotnet-coverage`, `dotnet-sonarscanner`, and the Aspire CLI (then `aspire certs trust`, so the integration tests can serve HTTPS), wraps restore/build/test in a Sonar session (`rombolshak_ahlcg_backend`), collects coverage across the whole process tree with `dotnet-coverage`, generates `coveragereport/` (HTML + Cobertura + SonarQube, excluding generated code and migrations), uploads `Cobertura.xml` to Coveralls.

Generated code has to be excluded in **two** places or the exclusion backfires. Filtering migrations out of the coverage report alone leaves Sonar analysing the source files with no coverage data for them, which it reads as zero — so the Sonar session also passes `sonar.coverage.exclusions` and `sonar.cpd.exclusions` for `**/Migrations/**`. Quality rules still apply to them, which matters because the one hand-written part of a migration is a `migrationBuilder.Sql(...)` backfill; if a finding there is ever genuinely unfixable, widen it to `sonar.exclusions` rather than suppressing rule by rule.

**frontend.yml** — Node 26 with npm cache, `npm ci`, `npm run ci:all`, then Playwright's system dependencies (`npx playwright install-deps chromium`) and `npm run test:component` (the F1 tier; `test:component` downloads the browser itself), Coveralls, then a SonarQube scan using `frontend/sonar-project.properties` (project key `rombolshak_ahlcg`).

**e2e.yml** — uses the .NET 11 SDK selected by the root `global.json` and Node, installs the Aspire CLI and runs `aspire certs trust` (same reason as `backend.yml`: `apiservice` binds its `https` launch profile even though the suite itself talks HTTP), `npm ci` and `npx playwright install chromium` in `e2e/`, then `npm test`. No Coveralls step and no Sonar step — this tier does not collect coverage (see [testing.md](testing.md)). Uploads the Playwright HTML report as an artifact on failure.

**Sonar** blocks a merge through the jobs, not through its own check: both scans set `sonar.qualitygate.wait=true`, so a failed quality gate fails the scan step and with it the `backend` or `frontend` job.

**chromatic** — a job in `ci.yml` that runs on every PR. When its filter did not match, it skips the Storybook build and calls the action with `skip: true`, which makes Chromatic post a passing `UI Tests` status without testing anything. The job therefore must never be skipped as a whole, or `UI Tests` (a required check) never appears. `exitZeroOnChanges` keeps visual changes from failing the job; they are accepted or rejected in Chromatic, which turns `UI Tests` green or red.

**auto-approve.yml** — approves non-draft PRs opened by `dependabot[bot]` or `rombolshak`, again on every push since the ruleset dismisses stale approvals, and turns on squash auto-merge for the Dependabot and Crowdin ones. Crowdin opens its PRs as `rombolshak`, so they are recognised by their `l10n_main` head branch. It satisfies the one-approval rule only; status checks still gate the merge. Depends on the repo setting that lets Actions approve pull requests.

Required secrets: `SONAR_TOKEN`, `CHROMATIC_PROJECT_TOKEN`. Coveralls and the frontend Sonar scan skip `dependabot[bot]`; backend Sonar start/end steps do not, so missing secret access can fail those runs ([#754](https://github.com/rombolshak/ahlcg/issues/754)). Chromatic also runs for Dependabot, so `CHROMATIC_PROJECT_TOKEN` must be a Dependabot secret: without it the skip call cannot authenticate and those PRs never get `UI Tests`.

## Debugging

- **Frontend state** — press backquote in the game view for the debug panel (JSON editor over the live store). `F9` applies the next recorded patch, `F8` restores the original state. Keys are mapped in `InputManagerService`.
- **Validation failures** — arktype rejections are logged with a `path`/`problem` before throwing; the path points at the offending field in `GameState`.
- **Animation glitches** — comment out the `Flip.from` call in `updateState` to see the raw state transition.
- **Backend** — the developer exception page, OpenAPI, and Scalar are Development-only. Migration output appears as the `migrator` resource's logs in the Aspire dashboard.

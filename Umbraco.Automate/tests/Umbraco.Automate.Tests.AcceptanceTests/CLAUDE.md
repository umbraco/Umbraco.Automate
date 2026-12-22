# Umbraco.Automate.Tests.AcceptanceTests

Playwright end-to-end tests that drive a **running** demo site
(`demos/vN/Umbraco.Automate.DemoSite`) through the backoffice, using
`@umbraco-cms/acceptance-test-helpers`. Specs live under `tests/DefaultConfig/`; auth is
bootstrapped by `tests/auth.setup.ts`. Commands are in [README.md](README.md).
Logic that doesn't need the running site (placement, layout, conversions) belongs in the client's unit tests instead: `npm test` in the Client folder, see the root CLAUDE.md.

Runs locally and in CI. The `AcceptanceTests` stage (Umbraco.Build's shared monorepo stage,
inserted by `azure-pipelines.yml`) runs alongside `Build` and gates pull requests too — see "How the CI stage works" below.

---

## The demo site is not committed — that is deliberate

Forms has `examples/Umbraco.Forms.TestSite` checked in. Automate does not, and should not: the
whole `demos/` tree is gitignored and generated per-developer by `scripts/install-demo-site.*`.
Consequences for this suite:

- There is **no fixed URL**. `Umbraco.Community.WorktreeDevPort` assigns each worktree its own
  stable port the first time its demo site starts, and saves it in a `wdp-port` file in that
  worktree's git dir. The main checkout gets `44380` when free. `git wdp-port` prints it, and
  `config.js` reads the same file.
- A demo site started from a **different worktree** has a different port, so `npm run config`
  will not find it. Pass `--worktree <path>` or `--port <number>` in that case. If `git wdp-port`
  is empty, the site has not started in this worktree under WorktreeDevPort 0.4.x yet.
- If `demos/vN/` does not exist, generate it with `scripts/install-demo-site.{sh,ps1}` or
  `/repo-setup`. Never create demo files by hand.

## Navigate by URL, never by clicking the sidebar

The sidebar's create buttons sit under the resizable `umb-split-panel` divider, which
intermittently **intercepts pointer events** — a normal `.click()` silently no-ops and the next
wait hangs with no useful error. This is confirmed in Automate, not just inherited from Forms.

`AutomateUiHelper` therefore exposes route builders (`automationCreateUrl`, `connectionEditUrl`,
`workspaceRootUrl`, …) mirroring `paths.ts` in the client, and every click it makes uses
`{ force: true }`. Add routes there rather than clicking through the tree.

One route trap: creating an automation inside a workspace takes `ua:workspace` as the parent
entity type. Passing `ua:automation-root` silently produces an automation whose `workspaceId` is
the empty Guid.

## Automate elements do not carry `data-mark`

`playwright.config.ts` sets `testIdAttribute: 'data-mark'`, which is the CMS backoffice
convention, so `getByTestId` reaches CMS chrome (`section-links`,
`workspace:action-menu-button`) but **not** any Automate component. Target Automate's own
elements by custom element name instead: `ua-automate-dashboard`, `ua-node-picker-modal`, and
the rest of the `ua-*` elements under `Umbraco.Automate.Web.StaticAssets/Client/src`. Grep the
client source to confirm a name before relying on it.

This also bites on the canvas: xyflow tags nodes `data-testid="rf__node-<id>"`, which
`getByTestId` will **not** find. `AutomateUiHelper.canvasNode()` matches the attribute directly.

The exception is anything the CMS renders **from a manifest**: workspace and entity actions get
`data-mark="workspace-action:<alias>"` / `"entity-action:<alias>"`, and property actions sit
behind `data-mark="open-property-actions"`. Those are the most stable handles there are — they
do not change with a label or a translation — so `clickEntityAction`, `workspaceAction` and
`openBindingPicker` use them, and the aliases live in `ConstantHelper.extensions`.

In Playwright MCP the test id attribute is the default `data-testid`, not `data-mark`, so
`getByTestId('workspace:action-menu-button')` finds nothing there. Use
`locator('[data-mark="…"]')` when reproducing by hand.

## The workflow canvas needs (almost) no drag and drop

The canvas is React plus xyflow, which looks unautomatable and is not. Every node renders as a
`group` with named buttons — `Settings`, `Delete`, `Add action`, and branch-specific variants
like `Add action — approved` or `Add action — body`. Edges carry accessible names
(`Edge from X to Y`) and their own `Insert action` / `Add filter` / `Delete connection` toolbar.
`Add action` opens `ua-node-picker-modal`, an ordinary searchable list of buttons.

So building a workflow is a sequence of clicks. `addActionFromNode()` covers the common case.

The one gesture with no button is **connecting two steps that already exist** — every `+`
creates a new step, so a merge (a branch rejoining a shared step) needs a real drag.
`connectHandles()` does it with `page.mouse`: handles are `.react-flow__handle.source` /
`.target`, named ones carry `data-handleid` (`true`, `false`, `approved`, `body`, `done`), and
the pointer must move in steps before xyflow starts a connection.

### Things that bite on the canvas

- **Save the step settings modal, or the step vanishes.** Picking an action adds the step
  provisionally and opens its settings; closing that modal without saving rolls the add back.
  Call `submitNodeSettings()` after every `addActionFromNode()`, and pick step types whose
  required settings have defaults (Delay, Run Script, Request Approval, If, While, Parallel)
  unless the spec fills the fields in.
- **The server does not keep seeded step ids.** `POST automations` assigns its own ids and
  rewires the connections, so the id a spec generated is not the one it gets back. Read the
  automation after creating it and look steps up with `AutomationApiHelper.stepByAlias()`;
  `addedSteps(before, after)` finds what the UI added.
- **A tier-1 workspace shows no actions in the picker.** Actions are scoped to what the
  workspace's service account may do, so with the empty service account the picker lists control
  flows only. Canvas specs that add actions need `automateServiceAccountWorkspace` even though
  they never run anything.
- **Filter the picker before clicking.** The list is taller than the modal, and a forced click on
  an entry below the fold fails with "Element is outside of the viewport" (`force` skips the
  scroll). `chooseActionInPicker` searches first, and `searchPicker` waits for the list to load,
  because a query typed while it is loading leaves "No items found".
- **Sidebar modals slide in.** A forced click during the animation fails with the same
  "outside of the viewport" error. `clickInModal()` waits for the control to be in the viewport.
- **Leaving an automation can raise `beforeunload`**, even without an edit. Playwright's default
  is to dismiss it, which cancels the navigation and hangs the next wait; the `umbracoAutomateUi`
  fixture accepts it instead.
- Assert on the saved model (connections, `sourceHandle`, `outcome`, positions) through the API,
  and use the canvas only for what the model cannot show (e.g. rendered nodes overlapping).

## Scope Actions-menu clicks

An entry like "Delete" exists in several places at once (the workspace Actions menu, canvas
nodes, membership rows), so an unscoped `getByRole('button', { name: 'Delete' })` fails on a
strict-mode violation. `clickAction()` scopes to `workspace:action-menu-button`.

## Automations need a workspace — use a fixture, in two tiers

A workspace is the container every automation belongs to, and the Automate sidebar menu is
gated behind at least one existing (`UA_WORKSPACES_EXIST_CONDITION_ALIAS`).

Inject one of two fixtures rather than building a workspace by hand:

| Fixture | Gives you | Use when |
| --- | --- | --- |
| `automateWorkspace` | A workspace with **no** service account (empty Guid key) | The default. Sidebar, tree, automation CRUD |
| `automateServiceAccountWorkspace` | A workspace with the shared `UserKind.Api` service account (Administrators) and user groups | The spec **runs** an automation, or **saves the workspace from the UI** |

The second case is easy to miss: the workspace settings view marks Service Account Key and User
Groups as required, so a tier-1 workspace cannot be saved from the UI at all even though the API
created it happily.

Both create a uniquely-named workspace and tear it down afterwards. The service account is not
torn down. Playwright only sets up a
fixture a test injects, so specs that need neither pay nothing.

Why two tiers: `serviceAccountKey` is marked `[Required]` but is a non-nullable `Guid`, so
`Guid.Empty` passes validation, and `WorkspaceService.CreateWorkspaceAsync` adds no check of its
own — the client itself scaffolds new workspaces that way. The workspace is then perfectly
usable, right up until something tries to execute: `WorkspaceServiceAccountResolver` returns
null for the empty key, so there is no execution identity.

A service account is a **CMS user of kind Api**, so it is created through the CMS user API, not
Automate's — `ServiceAccountApiHelper` wraps `umbracoApi.user.createDefaultUser(..., 'Api')`.
The user group it lands in decides what the automation may do; tests use Administrators so
permissions are never the reason a spec fails.

Specs share **one** account, from `serviceAccounts.getShared()`. It is found by email or created,
and never deleted, so one account stays on the site. The reason is a CMS limitation: a user that
`umbracoLog` or `umbracoContentVersion` refers to cannot be deleted (500, foreign key error), and
any automation that saves or publishes content gets its account referred to. Create a separate
account only when the spec needs different permissions, as `LibraryApiHelper.workspaceFor` does.

### Things that bite

- **Create and delete both require an admin backoffice user** (`RequireAdmin`). The test user is
  admin, so this works out of the box — but a spec that switches user starts getting 403s.
  `WorkspaceAccessHandler` also lets admins bypass workspace membership, which is why the
  fixtures leave `userGroups` empty.
- **Workspaces have no alias uniqueness check** on the server (only workspace *groups* validate
  unique names), so a fixed alias quietly piles up duplicates whenever a run dies before
  teardown. `createForTest` adds a random suffix for exactly this reason — do not remove it.
- **Teardown deletes automations before the workspace.** The server refuses (409) to delete a
  workspace that still has automations.
- **Run clean-up through `runAllSteps()`** (`CleanUp.ts`). It runs every step even when one fails,
  then throws one error listing the failures.

## Route Automate UI interaction through `AutomateUiHelper`

`lib/helpers/AutomateUiHelper.ts` is the single Page Object Model for the Automate backoffice.
When you author or edit a spec, Automate UI interactions must go through it — do not inline raw
locators or `page.*` calls for anything it covers. If a flow is missing, **add a method (and its
locators) to the helper** rather than hand-rolling it in a spec, so hardening stays in one place.

This also applies when driving the live demo site via Playwright MCP. MCP cannot `import` the
helper, but its locators are still the source of truth: read `AutomateUiHelper.ts` first and
reuse its selectors, so a manual repro matches what the specs do.

## The stale-bundle trap

The running demo site serves the **compiled bundle**, not your `src/`. After editing
`Umbraco.Automate.Web.StaticAssets/Client/src`, the tests validate whatever was last built.
Mass element-not-found failures that look like product bugs are usually this. Run a clean build
(`npm run build` at the repo root) before trusting a run, and re-run the full suite after any
rebuild.

Frontend installs happen at the **repo root**, not in the `Client` directory — this is an npm
workspaces monorepo, and installing in `Client` produces a spurious root lockfile diff. This
acceptance suite is deliberately **outside** the root workspaces, with its own lockfile, so
`npm ci` here is safe.

## Keep the helper package aligned to the CMS range

`@umbraco-cms/acceptance-test-helpers` is the one package here that must track `Umbraco.Cms.Core`
in `Directory.Packages.props` (currently 18.1.0). It is pinned `^18.1.0` so it floats within the
major. A stale pin can drift helper behaviour against the running site. Bumping affects the
**whole** suite — re-run everything after a bump.

Do not add `@umbraco-cms/backoffice` back. It used to be a devDependency here, pinned to the same
range, but nothing in `tests/`, `lib/`, `fixtures/` or the config imports it, and the helpers
package doesn't need it (it depends only on `tslib`, with `@playwright/test` as a peer). With
TipTap, Monaco, UUI and RxJS it was about 24k of the 27k installed files, and every CI leg paid
for it in "Restore acceptance test packages" (a median 50 s). The specs drive the backoffice in a
browser; they never import its code.

## Playwright version pin

`@playwright/test` is pinned to `1.60.0`. Forms hit a CI hang on `1.56.1`: its Chromium build is
fetched from a legacy CDN path that stalls on hosted agents. Keep this at 1.60.0 or later.

## Selector & assertion hygiene

- **Do not assert on user-facing labels.** They get localised and break selectors. The
  deliberate exceptions are the section tab in `UiHelpers.goToAutomateSection`, which has no
  stable alternative (its label lives in `ConstantHelper.sections.automate`), and the outcome-exit
  specs, whose acceptance criteria are about the English exit labels. Those live in
  `ConstantHelper.outcomeLabels` (use `withDefault()` for the "(default)" mark) and
  `ConstantHelper.staleOutcomeError()`; never spell them out in a spec.
- Prefer per-property `expect()` over opaque boolean helpers. `AutomationApiHelper.getFullByName`
  exists so a failure pinpoints the exact field.
- Expect pointer interception on elements under a resizable `umb-split-panel` divider and on
  icons nested in `uui-button`s. A normal `.click()` silently no-ops and a later wait hangs. Use
  `{ force: true }`. It shows up only in the click-action error log, never in a snapshot.

## API helpers throw on a failed call

Every helper in `lib/helpers` that creates, reads or updates something passes its response to
`ensureOk()` (`ApiResponse.ts`), which throws with the server's status and message. Do the same in
any helper you add. A helper that ignores a failed response hides the real error: in #442 a
rejected `create` showed up one step later as "Unexpected end of JSON input" from `getById`, and
the spec failed the same way on every CI attempt.

Deletes are checked too. Automate's own (`deleteById`) use `ensureDeleted()`: a 404 passes, any
other failure throws, so a leftover fails its own test and not a later one. CMS items use
`deleteCmsItem()`, which only warns, because the suite cannot fix CMS delete failures. A CMS
delete that hangs (30 s on SQLite) can still use up the teardown time and fail the test.

One deliberate exception: `postRunLifecycle` returns the raw response, because a refusal (409) is
behaviour a spec asserts on.

## Connection types come from installed packages

There is no built-in connection type. Whatever provider packages the site has installed is what
the type picker offers, so a spec must not assume. The demo site ships Umbraco.Automate.Slack,
and Slack is normally **unconfigured** (no client id/secret in appsettings), which leaves
"Authenticate with Slack" disabled. A connection record still creates, renames and deletes
without credentials — that is the boundary of what `connection.crud.spec.ts` covers.
Authenticating a connection needs real OAuth and is out of scope.

What can be covered without credentials, `connection.test.spec.ts` does:

- **Test connection saves first (#347)** is asserted on the saved record, not the test result,
  which is always a failure for an unauthenticated Slack connection.
- **The popup-blocked fallback (#348)** runs by stubbing its two inputs rather than configuring
  Slack: `stubOAuthProviderConfigured()` answers the status endpoint with `isConfigured: true`,
  `blockPopups()` makes `window.open` return null, and `interceptOAuthChallenge()` fulfils the
  challenge navigation on the site's own origin so the tab never leaves and its sessionStorage
  nonce stays readable. Set all three up **before** navigating to the connection.

## Known product gaps the suite pins with `test.fixme`

None at present. Both earlier ones are fixed and now covered in `automation.run.spec.ts`: Run
now offered on a draft (#366), and step outputs missing from the Runs view (#376).

The collection-view Create buttons that used to be dead (no `api` or `kind` on the
`collectionAction` manifests) were fixed in #297 and are now covered; `collectionCreateButton`
is the locator.

## The session dies mid-run — navigate through `goToUrl`

The CMS rotates refresh tokens. When the shared `umbracoApi` helper hits an expired token it
performs a **full re-login**, which invalidates the token the browser page is holding, and the
next UI navigation lands on the login screen. A spec that calls the API before driving the UI
never notices; a spec that only drives the UI fails with a bare `waitFor` timeout and a page
snapshot showing the login form. That is how the Overview dashboard smoke test failed while
every test around it passed.

`UiHelpers.goToUrl` handles it: navigate, detect the login form, re-authenticate, navigate
again. **Route every UI navigation through it** rather than calling `page.goto` or
`AutomateUiHelper.goToUrl` directly from a spec.

**Start a test with that navigation, not with `umbracoUi.goToBackOffice()`.** The CMS helper's
`goToBackOffice()` is a plain `page.goto('/umbraco')` that waits for the whole backoffice to boot,
and the `goToUrl` after it boots it again, so the first load is thrown away (about 5 s a test on
hosted agents). `goToUrl` already re-logs in when the session has expired. Only `auth.setup.ts`
needs it, to reach the login form.

Two details that make the detection work, both of which caught me out:

- The backoffice answers with a redirect chain, so the outcome is not decided at
  `domcontentloaded`. Race the login form against `section-links` before deciding.
- `isVisible()` is immediate and **ignores** a `timeout` option. Checking it straight after
  navigating always reported "not on the login screen", so the repair silently never ran.

## Local vs CI config diverges

`playwright.config.ts`: locally 30s timeout + 0 retries; CI 60s + 2 retries. A flake that only
bites in one place is usually this divergence, not a product bug.

## How the CI stage works

The `AcceptanceTests` stage is Automate's own `devops/ci/acceptance-tests.yml`, inserted through
`additional_tests` in `azure-pipelines.yml`, as Umbraco Forms does with its `devops/ci/` stages.
`azure-pipelines.yml` passes it the path patterns, the image and the Node version. The stage is
built from Umbraco.Build's step templates (`devops/monorepo/steps/*.yml@build`, unchanged). The
matrix, the npm cache, the frontend build cache, the demo site's start and wait, and the results
upload are Automate's own steps.

- **Depends on nothing (`dependsOn: []`), so it runs alongside `Build`.** It uses nothing
  `Build` produces, so waiting for it only cost ~3.5 min of wall-clock; the price is a wasted
  agent on the rare PR whose Build fails. It cannot depend on `Pack`, which is restricted to
  pushes on `vN/main`, `vN/dev`, `vN/hotfix/*` and `vN/release/*`, so the suite would never run
  on a pull request. The trade-off is that CI exercises **project references**, not a published
  package.
- **Skips or narrows itself on pull requests.** A small `Changes` job in the same stage sorts the
  PR's changed files into areas (the rules are in Umbraco.Build's
  `devops/monorepo/steps/detect-acceptance-changes.yml`, which the stage calls; Automate's
  `skip_paths`, `test_paths` and `smoke_paths` are in `azure-pipelines.yml`: update them when you
  add a project or move code). A PR touching only docs, repo tooling or the
  .NET unit/integration test projects skips the suite. A PR whose only acceptance changes are
  specs (`tests/`, `umbraco.config.ts`) runs **one** unsharded leg with Playwright's
  `--only-changed=HEAD~1 --pass-with-no-tests`: the changed specs plus any spec importing a
  changed file, plus the setup project. Every other acceptance-relevant change runs **one** leg of
  the `@smoke` tests: product `src/` (core, OpenIddict and Slack, front end and Management API
  included), `Directory.Packages.props`, the root `package*.json`, `scripts/install-demo-site.*`
  and the pipeline files alike. A PR that changes specs as well runs **two** legs, smoke and
  changed specs (`smoke+changed`): Playwright ANDs `--grep` with `--only-changed`, so no single leg
  covers both. A PR that changes `lib/` as well as specs (most feature PRs: new specs plus new
  helpers) runs smoke plus a leg with the spec files it adds or changes, by name
  (`smoke+files`): every spec imports `lib/index`, so `--only-changed` would pick the whole suite.
  That leg calls `npx playwright test <files>`, not `npm run test`, whose `DefaultConfig` filter
  Playwright would OR with the files. Build's change detection still says `full` for most of
  these; the stage's matrix step narrows it, as Umbraco Forms does. The whole sharded suite still
  runs on a PR that:
  - changes the acceptance project's config or packages (`package*.json`, `playwright.config.ts`,
    `tsconfig.json`), or `lib/` without adding or changing a spec: there is nothing narrower that
    would exercise it, and specs don't import the config files
  - has `[full acceptance]` in any of its commit messages. Use it for a change that warrants the
    whole suite (a CMS bump, a wide front-end change); pushing an empty commit with it works.
    A manual run of the PR's branch also runs everything.
  - targets anything but a `vN/dev` branch (`vN/main`, a release or hotfix branch), as in
    Umbraco Forms, since no `vN/dev` push after merge will run it

  Pushes and the nightly always run the whole suite, so a regression the smoke set misses shows
  up on the `vN/dev` push after merge. Use `HEAD~1`, never `HEAD^1`: npm runs the
  script through cmd.exe on Windows, where `^` is the escape character. The job condition skips
  only on an explicit `'false'`.
- **`@smoke` gates most product PRs, front end included.** Keep the tagged set small: one test
  per main path, not every case. Today that is the Automate section and Overview dashboard, the
  Management API, the sidebar and workspaces list, creating an automation, adding a step on the
  designer canvas, inserting a binding in the step settings, publishing and running an automation
  and opening the run, and the connection workspace with OpenIddict's OAuth editor. Tag a test
  `@smoke` when a broken boot, migration, DI registration, engine run or front-end bundle would
  fail it and no smoke test already would. If a `vN/dev` push catches a regression its PR's smoke
  leg missed, consider tagging the test that caught it. The automation list in a workspace and the
  version history have no tests yet, so smoke cannot cover them.
- **Is sharded across three parallel agents** (`shards` in the stage; a matrix from the `Changes`
  job, each leg with its own `testCommand`), each against its **own** demo site and SQL Server container. Specs
  share site data and the suite runs a single worker, so shards must not share a site. The shards
  are split by recorded test duration, not `--shard`: see "CI shards are split by duration" below.
  Every shard runs `auth.setup.ts` itself. Each shard pays the full setup (about 6 min of build,
  scaffold and first boot), so extra shards only help while the tests themselves dominate.
  Results and artifacts are named per leg.
- **Scaffolds the site with `scripts/install-demo-site.ps1`**, the same script developers run, so
  the CI leg and the local workflow cannot drift apart. No test site is committed. CI passes three
  switches developers don't use: `-SkipSolution` (no local `.slnx`), `-NoRestore` (no restore
  while scaffolding, since "Build demo site" restores once against the final package list) and
  `-SkipDevPort` (no `Umbraco.Community.WorktreeDevPort`, as `ASPNETCORE_URLS` fixes the port).
- **Builds the frontend first, or restores it from a cache.** Without `wwwroot` the Automate
  section silently fails to register and every UI spec fails with element-not-found. Every leg
  rebuilt the same bundles (median 52 s on the DXP pool, 78 s Microsoft-hosted) though most PRs
  change no frontend source, so each workspace's `wwwroot` (vite's `outDir`) has a `Cache@2`, and
  `npm ci` and `npm run build` run only when one misses. The key hashes everything the build
  reads: the root `package.json`, `package-lock.json` and `.npmrc`, every `*/src/*/Client/`
  folder (sources, the generated API client, `public/`, vite and tsconfig) and the stage file,
  which holds the build command. There are no `restoreKeys`: a near match would serve stale
  bundles, and CI would test old UI. A PR run reads what its target branch's runs saved and what
  its own earlier runs saved, and saves only for itself, so a PR that leaves the frontend alone
  hits from its first run, and one that changes it misses once. A leg saves only when it passes.
  **Adding a frontend workspace:** give its `wwwroot` its own `Cache@2` next to the others, and
  keep its Client folder under `*/src/*/`; until then "Check frontend cache" warns and every leg
  rebuilds. Nothing later in the leg needs the root `node_modules` that a hit skips: the
  acceptance project installs its own packages, and the scaffold and demo build need only `node`.
- **Caches npm packages, not NuGet packages.** Restoring the NuGet cache took a median 29 s (p90
  51 s) per leg, and Umbraco Forms found its acceptance NuGet cache cost more than it saved, so
  "Build demo site" restores from nuget.org. The npm and Playwright browser caches stay.
- **Starts the demo site early.** "Start demo site" runs as soon as the site is built, and the test project's `npm ci`, the Playwright install and the `.env` run while it boots
  (a first boot creates the database and runs the unattended install and the migrations). "Wait
  for demo site" then polls `/umbraco/management/api/v1/manifest/manifest/public` until it
  answers 200, for up to 15 minutes, fails at once if the site process has exited, and prints the
  last response and the end of the site's logs on a failure. Umbraco.Build's `demo-site.yml`
  starts and waits in one go, which is why these two steps are Automate's own; its `stop` is used.
- **Waits for the login screen's API, not `/umbraco`.** `/umbraco` answers 200 as soon as the site
  listens, but a first boot then runs the package migrations in the background (the Clean
  starter kit's import and publish take 15-20 s). Until they finish, and while the CMS (17.6+)
  seeds its content caches afterwards, every Management API controller answers 503 except
  `server/status` and `server/configuration`. The login screen's `manifest/public` and
  `authorize` calls landed in that window, the browser stayed on the 503 ("starting up" JSON, or
  "Website is Under Maintenance"), and `auth.setup.ts` timed out waiting for the login form: 9 of
  about 138 legs on hosted agents (builds 304554 to 311475), each costing 40+ s on retry.
  `manifest/public` is anonymous and behind the same maintenance filter, so its 200 means the
  login screen will load. Don't go back to polling `/umbraco`, and don't raise the login timeout
  instead.
- **`auth.setup.ts` waits for the login form or the "Sign in with Umbraco" button, whichever
  shows first** (`locator.or()`), and clicks the button only if it appeared. It used to give the
  button 10 s of its own first, which every leg spent, as the demo site has no external login
  provider.
- **Runs on Linux (`ubuntu-latest`) against SQL Server in a Docker container, not SQLite.** The
  legs run on the DXP agent pool `mdop-live-dxp`, or on Microsoft-hosted agents when a run is
  queued with `useDxpAgentPool` off. Umbraco.Build's `devops/steps/start-sql-server.yml` starts SQL
  Server 2022 and sets `CONNECTIONSTRINGS__UMBRACODBDSN` (random `sa` password per job), which with
  its provider name overrides the scaffold's connection string.
  Automate shares that connection (`UseNamedConnectionString = umbracoDbDSN`), so both move.
  The reason is a CMS deadlock on SQLite. The CMS cache-instruction sync job and an
  end-of-request cache-instruction insert can deadlock on `umbracoCacheInstruction`. With the
  CMS default `Cache=Shared`, the stuck write blocks every connection in the process, so
  `SQLite Error 6: 'database table is locked'` hits unrelated Automate and OpenIddict tables.
  The CMS retry policy then retries for ~9.5 min, and every spec in that window fails in fixture
  setup (build 289321). Forms moved its acceptance and integration legs to SQL Server for the same
  reason (umbraco/Forms#1420, #1537). Not LocalDB on Windows: released CMS versions don't detect
  SQL Server 2025 LocalDB (the `windows-latest` image's), so they never create the site's `.mdf`
  and the boot fails with SqlException 15350. **Do not move this back to SQLite to save time.** Local
  development stays on SQLite, where the stall is rare.
- **Windows step shells matter** if a step ever runs there again. `script:` is cmd on Windows, where the first `npm` (a `.cmd`)
  ends a multi-line step, so multi-line npm steps use `bash:`. `npx playwright install` stays on
  `script:`, because under `pwsh` it hangs after the download (seen in Forms).
- **Stops the site's whole process tree on `always()`** (`Process.Kill($true)`, which works on
  Linux, unlike Umbraco.Build's `taskkill` stop). The recorded PID is the `dotnet run` launcher. Killing only that orphans the site process, which keeps the log open and fails the
  upload.
- **Sets `CI: true` explicitly.** Azure does not set it, and the Playwright config keys its
  junit reporter, retries and timeouts off it — as does `postinstall.js`, which would otherwise
  try to run the interactive config prompt.
- It always publishes `results/` (traces, screenshots, video) and the demo site logs, named with
  the job attempt. A UI failure is rarely diagnosable from the error text alone. The condition is
  `always()`, as in Forms, because a job killed by its timeout is *cancelled*, and a cancelled job
  skips any step whose condition lacks `always()`, so the run that most needs diagnosing would
  upload nothing. `results/` is uploaded only when it exists: a leg that fails before Playwright
  runs has none, and the upload used to fail on it (build 300725).
- **`maxFailures` stops a run that is going nowhere.** If the site wedges, every remaining spec
  fails in setup with three attempts each, which used to run into the job timeout.

Two things to know if you edit the stage, or the Umbraco.Build steps it calls. Azure
macro-expands `$(name)` before bash or pwsh sees the script. PowerShell subexpressions such as
`$($process.Id)` are safe, because Azure only matches a variable name after `$(`, but bash
`$(command)` substitution is not. And
`config.js` is deliberately **not** used in CI: it is interactive and reads the per-worktree
port from the `wdp-port` file (what `git wdp-port` prints), which is a local-development
affordance, whereas CI fixes the URL via `ASPNETCORE_URLS` and writes `.env` directly.
The checkout needs `fetchDepth: 0`, like the Build stage: the demo site builds from project
references, and Nerdbank.GitVersioning fails on a shallow clone.

`Pack` waits for this stage. A failed or cancelled run stops packaging; a skipped one (a pull
request that didn't need the suite) doesn't.

## CI shards are split by duration (`shard-test-list.js`)

CI's three full-run shards don't use `--shard`. Each runs
`node shard-test-list.js <n>/3 playwright/shard-test-list.txt && npm run test -- --test-list playwright/shard-test-list.txt`
(the matrix in `devops/ci/acceptance-tests.yml`). The script lists the suite the way `npm run test`
runs it (`playwright test DefaultConfig --list --no-deps`), hands the tests out longest first to the
least loaded shard using `shard-timings.json`, and writes that shard's `--test-list`. `--shard`
gives each shard the same number of tests, so shard 1 always got the slow automation specs and
finished last: 824 s against 580 s for shard 4 (medians of 55 runs on four shards, November 2026).
The split works for any shard count; `shards` in the stage sets it.

- The test list comes from the live suite, so every test runs on exactly one shard. A new test with
  no recorded time counts as the median; out-of-date timings only make the split less even.
- The log of "Run acceptance tests" starts with each shard's estimate. When the real shard times
  drift apart, refresh the timings from a few recent green builds of this line's `dev` branch, with
  this folder's npm packages installed and `az login` done:
  `node update-shard-timings.js <buildId> <buildId> ...`
- Changing `shard-test-list.js`, `update-shard-timings.js`, `shard-timings.json` or the stage runs
  the full sharded suite on the PR.
- Renaming a test (adding `@smoke` included) changes its key: rename it in `shard-timings.json` too,
  or it counts as the median until the next refresh.
- `TEST_ARGS` in `shard-test-list.js` must match the `test` script in `package.json`, or the split
  and the run see different tests.
- The setup project still runs on every shard: Playwright adds it as a dependency of the listed
  tests (`--no-deps` only keeps it out of the split).
- `fullyParallel: true` is what lets the split go test by test. A file with a serial or
  default-mode describe stays whole, on one shard.
- The listing's JSON goes to a file, not stdout, because dotenv logs to stdout when the config
  loads it.

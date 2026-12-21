# Unit and component tests for the backoffice client

> **Status:** Shipped in #680 into `v19/dev` on 21-12-2026. Three follow-ups still open (below); the canvas spec move is handed to the canvas thread.

Branch `v19/feature/client-test-runner`, cut from `v19/dev`. Source: asked in chat, after a
spike (`v19/spike/component-test-runner`, not pushed).

## Problem

The backoffice client (`Umbraco.Automate.Web.StaticAssets/Client`, 408 `.ts`/`.tsx` files) has
no unit or component test runner. Every check on frontend behaviour goes through a Playwright
acceptance test, which needs a rebuilt bundle and a running demo site and takes about a minute.

That makes frontend work slow for the team and for agents. In the left-to-right canvas build,
builders ran Playwright more than 220 times, which was about 6 of its 10 active hours. Much of
what they checked was plain logic: placement, layout and model conversion.

## Approach

Add Web Test Runner with `@open-wc/testing` in Playwright's headless Chromium, as Umbraco Forms
does (`src/Umbraco.Forms.StaticAssets/web-test-runner.config.mjs`). This keeps one toolchain
across DXP products, and a real browser gives React Flow the layout it needs: jsdom fakes
`ResizeObserver` and element sizes.

React and its store dependencies ship only as CommonJS, and Rollup's CommonJS plugin loses
their named exports. So the config bundles them once per run with esbuild into ES modules that
keep their named exports, and resolves every import of them there. The spike proved this works.

Vitest's browser mode would handle React without that plugin, because it runs through Vite. It
was not chosen because it would be a second toolchain next to Forms and the CMS.

Tests live next to the code as `*.test.ts(x)`. A new `tsconfig.app.json` keeps them out of
`npm run build`, as Forms does. CI gets a client unit test stage, modelled on Forms'
`devops/ci/client-unit-tests.yml` and inserted through `additional_tests`.

## Tasks

- [x] Add Web Test Runner to the client: the dev dependencies, with `esbuild` declared
      explicitly; `web-test-runner.config.mjs` with a JUnit reporter; `tsconfig.app.json` and
      the `build`/`watch` scripts switched to it; `npm test` and `npm run test:watch`; mocha
      types in `tsconfig.json`. Add the first tests: `canvas/utils/placement.test.ts` and
      `canvas/utils/model-to-flow.test.ts` (round trip, "Any result", reachability,
      continuation handle). Take the spike's files as the starting point.
- [x] Load React in tests: the esbuild pre-bundle plugin for React, react-dom and
      `use-sync-external-store`, plus the React Flow and canvas stylesheets in the test page. Add
      `canvas/nodes/add-action-button.test.tsx`: render the real canvas nodes in `ReactFlow`,
      wait until they're measured, click the trigger's "+", and check the requested position is
      clear of a step already sitting there. Keep its assertions independent of flow direction:
      the left-to-right canvas feature changes where "+" places new steps.
- [x] CI: add `devops/ci/client-unit-tests.yml`, modelled on Forms': Node 24, the npm cache, the
      Playwright browser cached by Playwright's version, `npm test` in the client, and JUnit
      results published to the Tests tab. Insert it through `additional_tests` in
      `azure-pipelines.yml`, on the DXP agent pool when `useDxpAgentPool` is on.
- [x] Docs: in `CLAUDE.md`, add the client's `npm test` under Build Commands, and say when to
      write a unit or component test rather than an acceptance test.

## Out of scope

- Tests for the rest of the client. This change adds the runner and three proving test files.
- Lit element tests that need Umbraco contexts and translations. The runner supports them, but
  none are written here.
- The OpenIddict client (`Umbraco.Automate.OpenIddict.Core/Client`).
- The v17 and v18 lines. Port with `change-backport` once this merges, if wanted.
- Tests for the left-to-right canvas layout. They belong on that feature's branch once this
  merges.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: esbuild declared as ^0.27.7: it was not a top-level lockfile entry, only transitive via @web/dev-server-esbuild (change-build, task 1, agent)
- 21-12-2026: Config files glob includes *.test.tsx and the esbuild plugin has tsx: true already, for task 2 (change-build, task 1, agent)
- 21-12-2026: React Flow stylesheet URL resolved with createRequire and the depth of the hoisted node_modules, not hard-coded (change-build, task 2, agent)
- 21-12-2026: add-action-button test finds the landing spot on an empty canvas first, then puts the step there, so it holds for either flow direction (change-build, task 2, agent)
- 21-12-2026: Stage depends on nothing and has no skip_paths, so it runs on every PR including docs-only ones; unlike Forms it does not wait for BuildAndPack (change-build, task 3, agent)
- 21-12-2026: Playwright browser cache keyed on the installed playwright-core version, read from the client folder (change-build, task 3, agent)

## Follow-ups

- Decided 21-12-2026: once this merges, rebase the left-to-right canvas branch onto it and move
  its geometry specs (`canvas-ltr`, `canvas-tidy-up`, `canvas-rtl`; 99 new specs, mostly
  placement, layout and toolbar position) into component tests, keeping a few e2e journeys,
  before that PR merges.
- Whether to port the runner to v17 and v18.
- Skip the client unit test stage on docs-only PRs, as the acceptance stage's `skip_paths` does.
- `CLAUDE.md` says Node 22.x, but the root `package.json` asks for `>=24.13` and CI uses Node 24.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/680 (draft)

Demo site: not needed. The change adds tests and CI only, with no runtime change. The check
through the real entry point is `npm test` in the client, and the CI stage on the draft PR.

- Task 1: `663f4874`. npm test in the client: 2 files, 14 passed in headless Chromium; tsc -p tsconfig.app.json and tsconfig.json pass; npm run build passes; lockfile 381 added, 0 changed; reviewer PASS in 2 rounds; no screen, smoke is npm test
- Task 2: `9557e829`. npm test in the client: 3 files, 15 passed in headless Chromium; tsc -p tsconfig.app.json and tsconfig.json pass; npm run build passes; prettier clean; sabotage MAX_PLACEMENT_ATTEMPTS=0 makes the new test fail, placement.ts restored; reviewer PASS in 2 rounds; no screen, smoke is npm test
- Task 3: `46168d85`. YAML parses (azure-pipelines.yml, client-unit-tests.yml); npm test in the client: 3 files, 15 passed; reviewer PASS in 1 round (retry on browser install applied); stage run proven by the PR #680 pipeline run; no screen, no smoke beyond npm test
- Task 4: `c4c9187e`. docs only; npm test from the client and from the root with -w: 3 files, 15 passed; pre-review checks clean; reviewer PASS in 1 round; prettier --check fails on both CLAUDE.md files before and after the change (CRLF, unrelated lines); no screen, no smoke beyond npm test
- Task 3 note: the runner wrote the CI YAML itself rather than through a builder; its reviewer and the whole-change review both checked it.
- Whole-change review: FAIL, then PASS after one round (`b18e4a60`): `npm test` now typechecks the tests, and `CLAUDE.md` covers the one-time Chromium install and exact import paths. Full client run: 3 files, 15 passed.

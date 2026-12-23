# Move demo site tooling to WorktreeDevPort 0.4.1

> **Status:** Shipped in #704 into `v18/dev`. Two follow-ups still open (below); the v19 and v17 ports are #709 and #710.

Branch `v18/feature/worktree-dev-port-041`, cut from `v18/dev`. Source: asked in chat
(Rick: "upgrade in a PR for all three lines"). Ports to `v19/dev` and `v17/dev` follow.

## Problem

Every worktree's demo site gets port 44300, the main checkout included (it should get
44380). Two worktrees can't run their demo sites side by side without `--urls`, and tools
that look up "this worktree's port" all point at the same site.

## Repro

1. Generate a demo site with `scripts/install-demo-site.ps1` in two checkouts (the main one
   and a linked worktree), or use existing ones.
2. Start each with `dotnet run --launch-profile DemoSite`, one after the other.
3. Expected: the main checkout on 44380, the worktree on its own port from 44300 up.
   Actual: `git config --worktree --get wdp.port` is `44300` in both, and in every other
   worktree.

## Cause

- `scripts/install-demo-site.ps1:162` and `scripts/install-demo-site.sh:192` run
  `dotnet add package Umbraco.Community.WorktreeDevPort` with no version, so each demo froze
  whatever was latest when it was generated: 0.3.0 here.
- 0.3.0's `GetOrAssignPort` only skips ports something is listening on, not ports other
  worktrees have saved. On top of that, `git worktree add` copies the main checkout's
  `config.worktree` (with `wdp.port = 44300`) into every new worktree. 0.4.0 fixes the first
  ("New ports also skip any port another worktree already has saved"); 0.4.1 adds a
  repo-wide lock so worktrees starting at the same moment can't both take one port.
- 0.4.0 also moves the saved port out of `git config --worktree wdp.port` into a `wdp-port`
  file in the worktree's git dir, which `git worktree add` never copies, read with the
  `git wdp-port` alias the package adds on first run. Every reader in this repo uses the old
  storage:
  - `Umbraco.Automate/tests/Umbraco.Automate.Tests.AcceptanceTests/config.js:37`, plus that
    folder's `CLAUDE.md` and `README.md`
  - `CLAUDE.md:38-39` and `.claude/skills/demo-site-management/SKILL.md:10,118-126`
  - The npm `worktree-dev-port` helper `^0.3.0` (root `package.json:31`, the Client's
    `package.json:33`), used by `generate-openapi.js` and `scripts/test-site-address.js`.
    `^0.3.0` can't resolve to 0.4.x, and 0.4.1's `getPort()` reads the new file.

## Approach

Pin the NuGet package to `--version 0.4.1` in both install scripts, kept with the existing
`--no-restore` args and still skipped by `-SkipDevPort` / `--skip-dev-port`. Bump the npm
helper to `^0.4.1` in both `package.json` files and the root lockfile. `config.js` reads the
file at `git rev-parse --path-format=absolute --git-path wdp-port` (run in the chosen
worktree) rather than calling `git wdp-port`, so it works before the alias exists; `--port`
stays the override. Docs and the demo skill switch to `git wdp-port`, with a short migration
note. Reading the file directly over calling the alias: the alias only exists once a site
has started under 0.4.1 in this clone.

## Tasks

- [x] Pin `Umbraco.Community.WorktreeDevPort` 0.4.1 in `scripts/install-demo-site.ps1` and `.sh`, and bump the npm `worktree-dev-port` helper to `^0.4.1` (root and Client `package.json`, root `package-lock.json`)
- [x] Read the port from the `wdp-port` file in `config.js`, and update the acceptance tests' `CLAUDE.md` and `README.md`
- [x] Switch `CLAUDE.md` and the `demo-site-management` skill to `git wdp-port`, with a migration note for existing demos

## Out of scope

- The generated `demos/` sites themselves (gitignored, per developer). The migration note
  covers them.
- `docs/plans/` history that mentions `wdp.port`.
- Changing `WorktreeDevPort:MainWorktreePort` (stays 44380) or the port pool.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: Pinned version held in one variable per script ($worktreeDevPortVersion / WORKTREE_DEV_PORT_VERSION) (change-build, task 1, agent)
- 21-12-2026: config.js reads the wdp-port file via git rev-parse --git-path rather than the git wdp-port alias, which may not exist yet (change-build, task 2, agent)
- 21-12-2026: No fallback to the old git config wdp.port: git worktree add copies the main checkout's config.worktree (44300) into every worktree, and a 0.4.x site no longer listens there; config.js prints a migration hint instead (change-build, task 2, agent)

## Follow-ups

- `generate-openapi.js` and `scripts/test-site-address.js` say "start the demo site" when a running demo is still on 0.3.0; they could point at the migration note too.
- The pinned version appears in five places (both install scripts, `CLAUDE.md`, the demo skill, `config.js`'s hint); a later bump must change them together.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/704

Demo site: copy of the main checkout's `demos/v18` with WorktreeDevPort 0.4.1, started with
`dotnet run --launch-profile DemoSite` (no `--urls`) in this worktree and in a second linked
worktree `worktree-dev-port-041-b`; logs in the session scratchpad.

- Task 1: `1ce9dd44`. Review: FAIL then PASS (pin comment credited 0.4.1 for 0.4.0's changes; fixed). bash -n and PowerShell parser clean; lockfile diff limited to worktree-dev-port (5+/5-). Ran the script's add step (dotnet add package Umbraco.Community.WorktreeDevPort --version 0.4.1) in a v18 demo copy, started it with the DemoSite profile and no --urls: wdp-port file 44302 in .git/worktrees/worktree-dev-port-041, git wdp-port = 44302, listener is this worktree's DemoSite.exe; second worktree got 44303; 44300/44301 already saved by other worktrees.
- Task 2: `1d1e14ef`. Review: FAIL then PASS (stale 'reads from git config' line in the acceptance CLAUDE.md; migration hint made conditional and pointed at the root CLAUDE.md). node config.js --yes: this worktree -> 'Found demo site at https://localhost:44302'; --worktree worktree-dev-port-041-b -> 'Found ... 44303'; --port 44399 -> uses 44399; --worktree v19-dev (no wdp-port file, old wdp.port 44300) -> migration hint + 'No demo site port assigned', default 44380 URL. Subfolder, non-git and missing --worktree paths handled (reviewer).
- Task 3: `cf88df51`. Review: PASS (one wording suggestion taken: git wdp-port may not be a git command yet on a 0.3.0-only clone). Strict UTF-8, em dash on CLAUDE.md:38 is U+2014. git grep leaves wdp.port only in the migration notes and config.js's hint. Documented commands checked live: git wdp-port and cat "$(git rev-parse --git-path wdp-port)" print 44302 in this worktree and 44303 in worktree-dev-port-041-b.
- Finish: whole-change review PASS. Took its suggestion that the migration note say "each checkout's `demos/vN/...`" (`b71eb97a`); left the others (the version number repeated in docs; a 0.3.0 hint in `generate-openapi.js`) as Follow-ups. No C# or bundled frontend changed, so no `dotnet test`; `build-frontend.ps1` built cleanly on the bumped lockfile, and `scripts/test-site-address.js` (npm `getPort()`) found each worktree's own site. Both sites stopped; the second worktree removed.

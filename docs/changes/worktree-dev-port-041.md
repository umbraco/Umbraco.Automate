# Move demo site tooling to WorktreeDevPort 0.4.1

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
  worktrees have saved. 0.4.1 fixes that ("New ports also skip any port another worktree
  already has saved").
- 0.4.1 also moves the saved port out of `git config --worktree wdp.port` into a `wdp-port`
  file in the worktree's git dir, read with the `git wdp-port` alias the package adds on
  first run. Every reader in this repo uses the old storage:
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

- [ ] Pin `Umbraco.Community.WorktreeDevPort` 0.4.1 in `scripts/install-demo-site.ps1` and `.sh`, and bump the npm `worktree-dev-port` helper to `^0.4.1` (root and Client `package.json`, root `package-lock.json`)
- [ ] Read the port from the `wdp-port` file in `config.js`, and update the acceptance tests' `CLAUDE.md` and `README.md`
- [ ] Switch `CLAUDE.md` and the `demo-site-management` skill to `git wdp-port`, with a migration note for existing demos

## Out of scope

- The generated `demos/` sites themselves (gitignored, per developer). The migration note
  covers them.
- `docs/plans/` history that mentions `wdp.port`.
- Changing `WorktreeDevPort:MainWorktreePort` (stays 44380) or the port pool.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

## Follow-ups

## Log

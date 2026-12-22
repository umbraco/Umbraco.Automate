# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Repository Structure

This is a monorepo containing Umbraco.Automate and its add-on packages:

**Core:**

| Product                  | Description                                        | Location             |
| ------------------------ | -------------------------------------------------- | -------------------- |
| **Umbraco.Automate**     | Core automation system for Umbraco CMS             | `Umbraco.Automate/`  |

**Add-on packages:**

| Product                          | Description                                            | Location                        |
| -------------------------------- | ------------------------------------------------------ | ------------------------------- |
| **Umbraco.Automate.OpenIddict**  | Reusable OAuth infrastructure via OpenIddict WebIntegration | `Umbraco.Automate.OpenIddict/` |
| **Umbraco.Automate.Slack**       | Slack connection and actions                           | `Umbraco.Automate.Slack/`      |

Each product has its own solution file, CLAUDE.md, and can be built independently. For detailed guidance on a specific product, see its CLAUDE.md file.

## Development Environment

### Prerequisites

- .NET 11.0 SDK
- Node.js 22.x
- Git

### Demo Site

A demo Umbraco site is available at `demos/vN/Umbraco.Automate.DemoSite/` (N = major from `Umbraco.Cms.Core` version in `Directory.Packages.props`) for manual testing. Use the `/demo-site-management` skill to start/stop it.

- **Path convention:** demo sites live under `demos/vN/` â€” one directory per CMS major version line (e.g. `demos/v19/`, `demos/v18/`). Never the old top-level `demo/`. The whole `demos/` tree is gitignored and generated per-developer.
- **If `demos/vN/` doesn't exist**, generate it with `scripts/install-demo-site.{sh,ps1}` (auto-detects the version from your branch) or run `/repo-setup`. Do not create demo files by hand.
- One `DemoSite` profile for everyone — each worktree gets its own stable port, assigned once by the `Umbraco.Community.WorktreeDevPort` NuGet package and saved in a `wdp-port` file in that worktree's own git dir. The main checkout gets the familiar `44380` when free; other worktrees get the next free port from the pool
- Port lookup: `git wdp-port` (no output means the site hasn't started in this worktree yet; before the alias exists, use `cat "$(git rev-parse --git-path wdp-port)" 2>/dev/null`)
- **Demo generated on WorktreeDevPort 0.3.0?** Run `dotnet add package Umbraco.Community.WorktreeDevPort --version 0.4.1` in each checkout's `demos/vN/Umbraco.Automate.DemoSite` (or regenerate with the install script). Each checkout then picks a new port on its next start, as the old `wdp.port` git config is ignored; remove it with `git config --worktree --unset wdp.port`.

## Build Commands

### .NET

```bash
# Build individual product
dotnet build Umbraco.Automate/Umbraco.Automate.slnx

# Run tests for a product
dotnet test Umbraco.Automate/Umbraco.Automate.slnx
```

### Backoffice client

```bash
# Run the client's unit and component tests (from Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client)
npm test
npm run test:watch

# Or from the repo root
npm test -w Umbraco.Automate/src/Umbraco.Automate.Web.StaticAssets/Client
```

Tests run in headless Chromium through Web Test Runner, with no build and no demo site. Install the browser once first: run `npx playwright install chromium` from the Client folder, and again after a Playwright upgrade. They live next to the code as `*.test.ts` / `*.test.tsx`.

Logic and component behaviour that doesn't need the server (placement, layout, conversions, how a component reacts to a click) goes in a unit or component test. Acceptance tests prove the full journey through the running site.

React and `react-dom` ship only as CommonJS, so `web-test-runner.config.mjs` bundles them (and React Flow's CommonJS dependency `use-sync-external-store`) before the run. List each import path a test uses from a new CommonJS dependency, subpaths included, exactly as written, in `reactPackages` there.

CI runs them in their own `ClientUnitTests` stage (`devops/ci/client-unit-tests.yml`, through `additional_tests`), not Umbraco.Build's `test_frontend`, which installs no browser.

## Architecture Overview

### Standard Project Structure

**Core package** (Umbraco.Automate) follows this structure:

```
ProductName/
â”œâ”€â”€ src/
â”‚   â”œâ”€â”€ ProductName.Core/           # Domain models, services, interfaces
â”‚   â”œâ”€â”€ ProductName.Web/            # Management API (controllers, models)
â”‚   â”œâ”€â”€ ProductName.Web.StaticAssets/  # TypeScript/Lit frontend
â”‚   â”‚   â””â”€â”€ Client/                 # npm project
â”‚   â”œâ”€â”€ ProductName.Persistence/    # EF Core DbContext, repositories
â”‚   â”œâ”€â”€ ProductName.Persistence.SqlServer/  # SQL Server migrations
â”‚   â”œâ”€â”€ ProductName.Persistence.Sqlite/     # SQLite migrations
â”‚   â”œâ”€â”€ ProductName.Startup/        # Umbraco Composer for DI
â”‚   â””â”€â”€ ProductName/                # Meta-package bundling all
â”œâ”€â”€ tests/
â”‚   â”œâ”€â”€ ProductName.Tests.Unit/
â”‚   â”œâ”€â”€ ProductName.Tests.Integration/
â”‚   â””â”€â”€ ProductName.Tests.Common/
â”œâ”€â”€ ProductName.slnx                # Individual solution (XML solution format)
â””â”€â”€ CLAUDE.md                       # Product-specific guidance
```

### Core Concepts (Umbraco.Automate)

- **Providers** - Packages that contribute triggers and actions
- **Actions** - Reusable units of work (e.g. "Send Slack Message")
- **Triggers** - Events that start an automation (e.g. "Content Published")
- **Settings** - POCO models on actions/triggers that drive the config UI via EditableModels infrastructure
- **Automations** - User-defined trigger + steps sequences with draft/published lifecycle
- **Steps** - Configured instances of actions within an automation
- **Inputs/Outputs** - Runtime data flowing between steps
- **Filters** - Conditional logic controlling step execution
- **Runs** - Single executions of an automation, tracked with per-step status
- **Workspaces** - Admin-configured containers that group automations, control membership, and scope connections
- **Connections** - Named, reusable credential sets for external services, scoped to workspaces
- **Service Accounts** - Execution identity for automations (UserKind.Api), tied to workspaces

Built on [WorkflowCore](https://github.com/danielgerlag/workflow-core) with a provider-driven extensibility model.

See [docs/vocabulary.md](docs/vocabulary.md) for the complete terminology reference.

### WorkflowCore First

**Always prefer existing WorkflowCore features over building custom equivalents.** Before implementing anything related to workflow execution, persistence, scheduling, events, retries, compensation, branching, or step orchestration, check whether WorkflowCore already provides it (see the [WorkflowCore docs](https://github.com/danielgerlag/workflow-core) and source).

- Reuse built-in step bodies, control-flow primitives (`If`, `While`, `ForEach`, `Parallel`, `Schedule`, `Saga`, etc.), event handling, and persistence interfaces wherever possible.
- Extend via the documented extension points (custom `IStepBody`, `IWorkflowMiddleware`, `IPersistenceProvider`, `ILifeCycleEventHub`, etc.) rather than wrapping or replacing the engine.
- Only build a custom implementation when there is a concrete, documented reason WorkflowCore cannot meet the requirement (e.g. EF Core version conflict in the existing `IPersistenceProvider`, or a feature genuinely missing from the engine). Capture the reason in a comment, commit message, or design doc so future maintainers know why the deviation exists.
- When in doubt, ask before reimplementing â€” a custom implementation is the exception, not the default.

### Key Domain Services

| Service | Responsibility |
| --- | --- |
| `IAutomationService` | CRUD + publish/unpublish lifecycle |
| `IWorkspaceService` | Workspace management and membership |
| `IConnectionService` | Connection CRUD |
| `IAutomationRunService` | Run tracking and history |
| `IEntityVersionService` | Version history |

### Runtime & Dispatch

- Custom lightweight outbox pattern (`IOutboxStore`, `OutboxDispatcher`) for reliable trigger dispatch â€” replaced DotNetCore.CAP
- `TriggerEventHandler` / `TriggerNotificationHandler` integrate with Umbraco notifications
- Custom `IPersistenceProvider` for WorkflowCore (avoids external EF provider to prevent EF Core version conflicts)

### Security

- Workspace-based access control with membership checks
- Automate section access authorization policy
- Service account execution identity (runs as `UserKind.Api`)
- SSRF protection handler for HTTP actions
- Sensitive field masking for credentials in API responses

### Built-in Triggers

| Trigger | Description |
| --- | --- |
| `ManualTrigger` | Manual invocation |
| `ScheduledTrigger` | CRON-based scheduling |
| `WebhookTrigger` | HTTP webhook endpoint with signature auth |
| `ContentPublishedTrigger` | Content publication events |

### Built-in Actions

| Action | Description |
| --- | --- |
| `DelayAction` | Pause execution for a duration |
| `HttpRequestAction` | Make HTTP requests (with SSRF protection) |
| `LogMessageAction` | Write to automation run log |
| `PublishContentAction` | Publish Umbraco content |

### Versioning & Publishing

Automations follow a draft/published lifecycle consistent with the Umbraco content model. Version history is tracked via `IEntityVersionService`.

## Key Files

| File                                    | Purpose                                                |
| --------------------------------------- | ------------------------------------------------------ |
| `<Product>/version.json`                | Per-product version (Nerdbank.GitVersioning)           |
| `<Product>/changelog.config.json`       | Per-product scopes for changelog generation            |
| `<Product>/CHANGELOG.md`               | Per-product changelog (auto-generated from git history)|
| `docs/engineering-spec.md`              | Full technical specification                           |
| `docs/functional-overview.md`           | Business-focused feature overview                      |
| `docs/identity-ownership-permissions.md`| Workspaces, service accounts, access control spec      |
| `docs/vocabulary.md`                    | Standard terminology reference                         |
| `docs/plans/<feature-slug>/`             | Per-feature plan folder (BRIEF, ARCHITECTURE, SPEC, STORIES, PLAN, BUILD-LOG, DECISION-LOG) |

## Feature Plans

- **Per-feature plan folders** live at `docs/plans/<feature-slug>/` (one folder per feature, one file per planning phase: `BRIEF.md`, `ARCHITECTURE.md`, `SPEC.md`, `STORIES.md`, `PLAN.md`, `BUILD-LOG.md`, plus `README.md` and `DECISION-LOG.md`).
- `docs/plans/internal/` holds older single-file plans. Leave them as they are; don't add new folders there.
- **Finding the current feature's plan folder:** match the current branch/worktree name against the folder slugs under `docs/plans/`.

## Database

- SQL Server and SQLite supported via EF Core
- Each product has its own migrations:
  - Core prefix: `UmbracoAutomate_`
  - OpenIddict prefix: `UmbracoAutomateOpenIddict_`
- Core domain tables: Automation, Step, AutomationRun, StepRun, Workspace, Connection, OutboxMessage
- Core engine tables: WorkflowInstance, ExecutionPointer, EventSubscription, Event, ScheduledCommand
- OpenIddict tables: umbracoAutomateOpenIddictCredentials

## Target Framework

- .NET 11.0 (`net11.0`)
- Umbraco CMS 19.x (minimum `19.0.0`, no upper bound; see `Directory.Packages.props`)
- WorkflowCore 3.9.0
- EF Core 11.x
- Central Package Management via `Directory.Packages.props`

## Multi-Version Support

Umbraco.Automate major versions track Umbraco CMS major versions, and multiple version lines may be in active support simultaneously (following the [Umbraco CMS LTS/EOL policy](https://umbraco.com/products/knowledge-center/long-term-support-and-end-of-life/)). All branches are version-prefixed (`vN/dev`, `vN/main`, `vN/feature|release|hotfix/*`); `claude/*` is exempt. See [CONTRIBUTING.md](CONTRIBUTING.md) for the full branch model, active version lines, support policy, and backport workflow.

### Keep Active Versions in Sync

A bug fix or feature is developed against one version line but usually applies to every version still in an active phase. **Before treating any fix or feature as done, ask whether it should be ported to the other active version(s) and confirm with the user.** This applies in both directions â€” a fix on `v18/dev` may need backporting to `v17/dev`, and a fix on `v17/dev` may need porting up to `v18/dev`. Respect each version's phase: security phase â†’ security patches only; EOL â†’ skip unless explicitly requested. Version lines are maintained independently (no forward-merge), so port each one via the Backport Workflow in CONTRIBUTING.md.

## Coding Standards

These standards apply to all packages in this repository. Sub-project CLAUDE.md files should reference this document for shared conventions.

### Method Naming Conventions

#### Async Methods: `[Action][Entity]Async`

All async service methods MUST follow the pattern `[Action][Entity]Async`:

| Component  | Description                              | Examples                                                                                       |
| ---------- | ---------------------------------------- | ---------------------------------------------------------------------------------------------- |
| **Action** | Verb describing the operation            | `Get`, `Create`, `Update`, `Delete`, `Save`, `Find`, `List`, `Validate`, `Execute`, `Generate` |
| **Entity** | Noun describing what's being operated on | `Automation`, `Action`, `Trigger`, `Provider`, `Step`, `Run`                                   |
| **Async**  | Required suffix for async methods        | Always `Async`                                                                                 |

**Correct Examples:**

```csharp
Task<Automation?> GetAutomationAsync(Guid id, CancellationToken ct);
Task<Automation> CreateAutomationAsync(Automation automation, CancellationToken ct);
Task DeleteAutomationAsync(Guid id, CancellationToken ct);
Task<IEnumerable<AutomationRun>> GetRunsAsync(CancellationToken ct);
Task<PagedResult<Automation>> GetAutomationsPagedAsync(int skip, int take, CancellationToken ct);
```

#### Variations and Qualifiers

Qualifiers like `ByAlias`, `Paged`, `All`, `Default` come after the entity:

```csharp
Task<Automation?> GetAutomationByAliasAsync(string alias, CancellationToken ct);
Task<IEnumerable<Automation>> GetAllAutomationsAsync(CancellationToken ct);
```

### Repository Access Pattern

**Repositories are internal implementation details of their corresponding service.** Only the entity's service class may access its repository directly.

### Extension Methods

All extension methods MUST be placed in the `Umbraco.Automate.Extensions` namespace (or the product-specific equivalent) for ease of discovery via IntelliSense.

## Commit Message Format

All commits should follow the [Conventional Commits](https://www.conventionalcommits.org/) specification:

```
<type>(<scope>): <description>
```

**Valid types:** `feat`, `fix`, `docs`, `chore`, `refactor`, `test`, `perf`, `ci`, `revert`, `build`

**Valid scopes:** `core`, `provider`, `action`, `trigger`, `automation`, `step`, `settings`, `ui`, `frontend`, `api`, `deps`, `ci`, `docs`, `release`

**Scope must not repeat the type** - commitlint's `scope-not-type` rule rejects `ci(ci):`, `docs(docs):`, `build(build):`. Drop the scope (`ci: ...`) or use a more specific one (`ci(hooks): ...`).

**Subject must be sentence-case** - Capitalize the first word after the scope.

## Security process

How `advisory-fix` handles a reported vulnerability in this package.

- Report a vulnerability to: security@umbraco.dk
- Reports arrive as: a work item in the InfoSec project on Azure DevOps, which names the GitHub security advisory when there is one
- Read with: the Azure DevOps MCP server for the work item, and the GitHub CLI for the advisory
- Updates go to: a private Slack channel per advisory, named dxp-security-{ticket} (moving to dxp-automate-security-{ticket}; check which one exists)
- Security team needs: affected and fixed version ranges for each package, and everything gathered for the advisory before release (description and impact, affected and patched versions, workarounds, severity, anything else known); InfoSec uses what they need, including to request the CVE
- Approves release: the release date is approved in advance by InfoSec; the dev team pushes the release on that date
- Release timing: InfoSec decides the severity (CVSS 3.1), sometimes asking the team for a view. Critical or High: fix every supported version as soon as possible; a blog post goes out on the Thursday and the release on the following Tuesday, or at once if the issue is under active exploitation. Moderate: fix every supported version within a reasonable time, with a blog post on release day. Low: decide whether to fix; if so, it ships in the next minor, with LTS versions patched the same day, and a short note in the release blog post. If, on a Cloud site with the product installed, the issue could affect Cloud's infrastructure or other sites on the same shared resources, InfoSec invites the Cloud team, who need to know before 14:00 CEST on the Thursday before release. Release candidates are left out of the advisory: fix the RC branch too, but list only stable releases in its affected and patched versions.
- Private fork: GitHub advisory fork
- Advisory published by: InfoSec, once the release is out

## Issue tracker
- Type: GitHub Issues
- Location: umbraco/Umbraco.Automate (same repo as the source code)
- Access: `gh` CLI
- State labels: ready â†’ `state/sprint-candidate`, needs-decision â†’ `state/needs-design`, blocked â†’ `state/blocked`, in-progress â†’ `state/in-progress`, needs-info â†’ `question`, needs-investigation â†’ no label (comment only; the issue stays untriaged until proven)
- Needs-info timeout: 30 days

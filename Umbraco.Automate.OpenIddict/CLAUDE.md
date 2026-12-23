# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

> **Note:** This is the Umbraco.Automate.OpenIddict package. See the [root CLAUDE.md](../CLAUDE.md) for shared coding standards, build commands, and repository-wide conventions.

## Build Commands

```bash
# Build the solution
dotnet build Umbraco.Automate.OpenIddict.slnx

# Run tests
dotnet test Umbraco.Automate.OpenIddict.slnx
```

## Architecture Overview

Umbraco.Automate.OpenIddict provides reusable OAuth connection infrastructure for Umbraco Automate using OpenIddict Client WebIntegration. It enables provider packages (Slack, GitHub, etc.) to add OAuth flows with minimal boilerplate.

### Project Structure

| Project | Purpose |
| --- | --- |
| `Umbraco.Automate.OpenIddict` | Core RCL: domain model, services, controllers, persistence, property editor |
| `Umbraco.Automate.OpenIddict.Persistence.SqlServer` | SQL Server EF Core migrations |
| `Umbraco.Automate.OpenIddict.Persistence.Sqlite` | SQLite EF Core migrations |

### Key Concepts

- **OAuthCredentials** — Stored OAuth tokens (access, refresh, expiry, scopes) for a single provider authorization
- **OAuthConnectionTypeBase** — Abstract base class for OAuth-enabled connection types; provider packages extend this
- **IOAuthProviderConfigurationSource** — Replaceable source for provider app credentials (client ID/secret). Default reads from `IConfiguration` at `Umbraco:Automate:Providers:{providerName}`
- **OpenIddictClientCredentialsConfigurator** — `IPostConfigureOptions<OpenIddictClientOptions>` that patches credentials and redirect URIs onto OpenIddict registrations at runtime via `IOAuthProviderConfigurationSource`
- **OAuthChallengeController** — Initiates the OAuth popup flow (anonymous, like the callback; it only redirects to the external provider and is secured by the state token validated on callback)
- **OAuthCallbackController** — Handles provider redirects, exchanges codes for tokens, stores credentials, and hands the editor a short-lived credential token (not the credential id)
- **OAuthCredentialsHandoffProtector** — Issues/reads that token (Data Protection, dedicated purpose, 15-minute lifetime)
- **OAuthCredentialsBindingHandler** — `IConnectionSettingsSaveHandler` that, on connection save, keeps an unchanged credential id or exchanges a valid token for the id; a credential can only be used by one connection. A raw id that matches no credential (e.g. carried over from another environment by Umbraco Deploy) is ignored — the connection keeps its current credential, or stays unauthenticated — while a raw id of an existing credential is rejected
- **OAuthCredentialsCleanupJob** — Recurring job that deletes credentials no connection refers to, once untouched for 24 hours
- **IOAuthCredentialsService** — Service for credentials CRUD and transparent token refresh
- **OAuth Property Editor** (`Umb.Automate.OAuth`) — Lit component handling the popup OAuth flow UI

### How It Works

1. Provider packages register their OpenIddict WebIntegration provider at startup (e.g. `.AddSlack(_ => { })`) — no credentials needed
2. `OpenIddictClientCredentialsConfigurator` patches client ID/secret from `IOAuthProviderConfigurationSource` and sets the callback URI from convention (`automate/oauth/callback/{provider}`)
3. Connection settings reference an `OAuthCredentialsId` via the OAuth property editor (the editor submits a credential token; the save stores the id)
4. The challenge controller redirects to the provider's authorize page in a popup
5. The callback controller exchanges the auth code for tokens and stores them as `OAuthCredentials`
6. At runtime, actions send requests with `OAuthConnectionTypeBase.SendWithAccessTokenAsync()`, which gets the token from `GetValidAccessTokenAsync()` (refreshed when it is close to expiry) and, when the service rejects it, refreshes once and sends once more. A connection type overrides `IsAccessTokenRejectedAsync()` when its service doesn't answer 401
7. All refreshes for one credential and token share a single request within the process, because some services accept a refresh token only once. The refresh runs apart from the caller's cancellation and Umbraco scope, so new tokens are always stored

### Database

- Migration prefix: `UmbracoAutomateOpenIddict_`
- DbContext: `OpenIddictDbContext`
- Tables: `umbracoAutomateOpenIddictCredentials`

## Key Namespaces

- `Umbraco.Automate.OpenIddict.Credentials` — Domain model, service interface
- `Umbraco.Automate.OpenIddict.Credentials.Persistence` — EF Core DbContext, entities, factory, repository
- `Umbraco.Automate.OpenIddict.ConnectionTypes` — OAuth connection type base class
- `Umbraco.Automate.OpenIddict.Controllers` — OAuth challenge and callback endpoints
- `Umbraco.Automate.OpenIddict.Providers` — Provider configuration source, credentials configurator
- `Umbraco.Automate.OpenIddict.Configuration` — Composer and DI registration
- `Umbraco.Automate.OpenIddict.Extensions` — Extension methods (`AddAutomateOpenIddict`)

## Dependencies

- Umbraco CMS 19.x
- Umbraco.Automate.Core
- OpenIddict.Client.WebIntegration 7.x (minimum 7.7.2, matching the CMS)

## Commit Scopes

Use these scopes for conventional commits affecting this package:

`openiddict`, `oauth`

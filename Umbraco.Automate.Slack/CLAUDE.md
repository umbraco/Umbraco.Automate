# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

> **Note:** This is the Umbraco.Automate.Slack package. See the [root CLAUDE.md](../CLAUDE.md) for shared coding standards, build commands, and repository-wide conventions.

## Build Commands

Run these from `Umbraco.Automate.Slack/`:

```bash
# Build the solution
dotnet build Umbraco.Automate.Slack.slnx

# Run all tests (unit + integration)
dotnet test Umbraco.Automate.Slack.slnx

# Run one test project
dotnet test tests/Umbraco.Automate.Slack.Tests.Unit
dotnet test tests/Umbraco.Automate.Slack.Tests.Integration
```

## Architecture Overview

Umbraco.Automate.Slack is a provider package that adds Slack connectivity to Umbraco Automate. It uses the OpenIddict package for OAuth authentication and provides Slack-specific actions.

### Project Structure

One RCL project organized by domain, plus a unit and an integration test project:

```
Umbraco.Automate.Slack/
├── src/Umbraco.Automate.Slack/
│   ├── Actions/                    # Slack actions (Send Message, etc.)
│   ├── Configuration/              # Composer, Slack V2 OAuth handlers, user scope configuration
│   ├── Connection/                 # Connection type and settings
│   ├── buildTransitive/            # Ships the appsettings JSON schema to consuming sites
│   └── UmbracoAutomateSlackSchema.cs  # Shape of the generated appsettings JSON schema
├── tests/
│   ├── Umbraco.Automate.Slack.Tests.Unit/
│   └── Umbraco.Automate.Slack.Tests.Integration/
└── Umbraco.Automate.Slack.slnx
```

### How It Works

1. `SlackComposer` registers the Slack provider with OpenIddict WebIntegration — credentials, scopes and callback URI are applied automatically by the OpenIddict package. It also adds the `SlackOAuthHandlers` event handlers, which switch the flow from Slack's OIDC "Sign in with Slack" endpoints to the Slack OAuth V2 endpoints so bot and user scopes can be requested
2. `SlackOAuthHandlers` send user scopes in Slack's `user_scope` parameter and read Slack's non-standard V2 token response: the user token under `authed_user`, comma-separated scopes and the team name. In a user-only flow the user token, refresh token and expiry become the stored credential
3. `SlackConnectionType` defines the Slack connection type using `OAuthConnectionTypeBase` and validates a connection by calling Slack's `auth.test`
4. `SlackConnectionSettings` holds the `OAuthCredentialsId` linking to stored tokens
5. Actions (e.g. `SendMessageAction`) call the Slack Web API through `SlackConnectionType.SendWithAccessTokenAsync`, which renews a token Slack rejects. Slack answers those with HTTP 200, so `SlackConnectionType` looks for `token_expired` and `invalid_auth` in the body

### Configuration

Provider credentials and scopes are configured via `appsettings.json`. `Scopes` are bot scopes; `UserScopes` are sent as Slack's `user_scope` parameter (leave empty for a bot-only token):

```json
{
  "Umbraco": {
    "Automate": {
      "Providers": {
        "Slack": {
          "ClientId": "your-slack-app-client-id",
          "ClientSecret": "your-slack-app-client-secret",
          "Scopes": ["chat:write"],
          "UserScopes": []
        }
      }
    }
  }
}
```

## Testing

Both projects use xUnit and Shouldly, and target the Slack project directly (no Umbraco site needed).

- **`Umbraco.Automate.Slack.Tests.Unit`** — pins `SlackOAuthHandlers.ExtractUserAccessToken` against Slack's V2 token response: bot + user and user-only flows, scopes, team name, refresh token and expiry promotion, and non-Slack or non-authorization-code requests being left alone. `SlackOAuthTestContext` builds the OpenIddict `ProcessAuthenticationContext` the handler runs against.
- **`Umbraco.Automate.Slack.Tests.Integration`** — drives the OAuth sign-in and token refresh end to end. `SlackOAuthTestHost` starts a real ASP.NET Core host on Kestrel with the OpenIddict client wired as `AddAutomateOpenIddict` and `SlackComposer` wire it, the real OAuth challenge and callback controllers, and the real credentials service and repository over a throwaway SQLite file. Only Slack's HTTP endpoints are faked (`FakeSlackHandler`). The tests then check what landed in `umbracoAutomateOpenIddictCredentials`. The host also runs the real Send Slack Message action and connection test, for what happens when Slack rejects a token.

## Dependencies

- Umbraco.Automate.Core
- Umbraco.Automate.OpenIddict
- OpenIddict.Client.WebIntegration 7.6.x (`[7.6.0, 7.999.999)` in the root `Directory.Packages.props`)

The two Automate dependencies are project references by default; build with `-p:UseProjectReferences=false` to use their NuGet packages instead.

## Commit Scopes

Use these scopes for conventional commits affecting this package (from `changelog.config.json`):

`provider`, `slack`

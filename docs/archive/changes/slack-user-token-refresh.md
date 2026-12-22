# Refresh Slack user tokens when token rotation is on

> **Status:** Shipped in #695 into `v18/dev` on 21-12-2026, ported in #699 (v19) and #700 (v17). One follow-up still open (below).

Branch `v18/feature/slack-user-token-refresh`, cut from `v18/dev`. Source: tracker issue #652.

## Problem

A Slack connection that asks only for user scopes (no bot scopes) stops working 12 hours
after sign-in when the Slack app has token rotation turned on. Automate stores the user token
with no refresh token and no expiry, so it keeps using the token after Slack has expired it,
and the connection has to be authenticated again. Nothing warns about it beforehand.

## Repro

Not reproducible here against a live Slack app. The stand-in is a handler test:

1. Give `SlackOAuthHandlers.ExtractUserAccessToken` an authorization-code
   `ProcessAuthenticationContext` for the Slack registration whose V2 token response has no
   top-level `access_token`, and an `authed_user` object with `access_token`,
   `refresh_token` and `expires_in` (rotation on).
2. Expected: the context's `BackchannelAccessToken`, `RefreshToken` and
   `BackchannelAccessTokenExpirationDate` come from `authed_user`, so the callback stores a
   refresh token and an expiry. Actual: only `BackchannelAccessToken` is set; the stored
   credential has `RefreshToken` and `ExpiresUtc` null.

With a live app: create a Slack app with token rotation and only user scopes, authenticate
a Slack connection, and check `umbracoAutomateOpenIddictCredentials`: `RefreshToken` and
`ExpiresUtc` are null.

## Cause

- `Umbraco.Automate.Slack/src/Umbraco.Automate.Slack/Configuration/SlackOAuthHandlers.cs:303-318`:
  the user-only branch promotes `authed_user.access_token` to `context.BackchannelAccessToken`
  but never reads `authed_user.refresh_token` or `authed_user.expires_in`. Slack's V2
  response puts those under `authed_user` for user tokens, and OpenIddict only reads the top
  level (`ResolveValidatedBackchannelTokens`).
- Downstream, `OAuthCallbackController` (lines 62-101) gets no refresh token and stores a
  null `ExpiresUtc`, and `OAuthCredentialsService.GetValidAccessTokenAsync` (line 75) treats
  that as never expiring.
- Values set at this handler's stage do reach the callback: the handler runs at
  `ValidateUserInfoToken + 501`, after `ResolveValidatedBackchannelTokens`,
  `ValidateRequiredBackchannelTokens` and `ValidateRefreshToken`, and
  `OpenIddictClientAspNetCoreHandler` copies `context.RefreshToken` and
  `context.BackchannelAccessTokenExpirationDate` into the authentication properties once the
  pipeline ends (OpenIddict 7.6.0, the version the range resolves to).
- Refresh grant: Slack returns a refreshed user token at the top level (`token_type: user`),
  as Slack's own SDK reads it (`slack_sdk/oauth/token_rotation/rotator.py`,
  `perform_user_token_rotation`). OpenIddict's normal extraction handles it, so the refresh
  grant needs no handler of its own.
- Same cause elsewhere: the bot-and-user flow never refreshes the stored `UserAccessToken`.
  Nothing reads that token today; left out (see Out of scope).

## Approach

In the user-only branch of `ExtractUserAccessToken`, also set `context.RefreshToken` from
`authed_user.refresh_token` and `context.BackchannelAccessTokenExpirationDate` from
`authed_user.expires_in` (now plus the seconds, from the options' `TimeProvider`, as
OpenIddict does for the top level). With rotation off Slack sends neither, and nothing
changes. Doing it in the existing handler, rather than a new one, keeps the "which token is
primary" decision in one place. The Slack product has no test project yet, so this adds
`Umbraco.Automate.Slack.Tests.Unit`, in the Slack and root solutions (CI runs `dotnet test`
on the root solution).

## Tasks

- [x] Add the `Umbraco.Automate.Slack.Tests.Unit` project (xUnit, Shouldly, Moq, as
      `Umbraco.Automate.OpenIddict.Tests.Unit`), add it to `Umbraco.Automate.Slack.slnx` and
      `Umbraco.Automate.slnx`, make the Slack assembly's internals visible to it, and add
      tests pinning `ExtractUserAccessToken`'s current behaviour (bot+user, user-only).
- [x] In the user-only branch, lift `authed_user.refresh_token` and `authed_user.expires_in`
      to `context.RefreshToken` and `context.BackchannelAccessTokenExpirationDate`. Tests with
      rotation on (both set, expiry from the `TimeProvider`) and rotation off (neither set),
      and that the bot+user flow keeps the bot token's refresh token and expiry.
- [x] Prove it through the real entry point as far as it runs without a live Slack app: a
      `Umbraco.Automate.Slack.Tests.Integration` project that boots a real ASP.NET Core host
      with the OpenIddict client configured as `UmbracoBuilderExtensions` and `SlackComposer`
      configure it (Slack web provider plus `SlackOAuthHandlers.Descriptors`), the real
      `OAuthCallbackController`, `OAuthCredentialsService` and `EFCoreOAuthCredentialsRepository`
      on in-memory SQLite (the `umbracoAutomateOpenIddictCredentials` table), and Slack's HTTP
      endpoints stubbed (discovery and `oauth.v2.access`). Tests: (a) challenge, then the
      callback with the code and state, through OpenIddict's real handler chain: user-only
      with rotation on stores `RefreshToken` and `ExpiresUtc`; user-only with rotation off
      stores neither; bot+user keeps the bot token's values; (b) the refresh grant: an expired
      stored user-only credential read through `GetValidAccessTokenAsync` is renewed from a
      top-level refresh response (`token_type: user`) and the row is updated. Run (a)'s
      rotation-on test once against the pre-fix handler to show it red, and record both runs.

## Out of scope

- Refreshing `UserAccessToken` separately in the bot-and-user flow: nothing reads it today.
- A refresh token with no expiry (#653).
- Any behaviour or public API change to `Umbraco.Automate.OpenIddict` (a test-only
  `InternalsVisibleTo` excepted, see Decisions).

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 21-12-2026: Host the real challenge and callback controllers on Kestrel with DisableTransportSecurityRequirement (plain http) and DisableTokenStorage (no Umbraco OpenIddict core in the host); test-only (change-build, task 3, agent)
- 21-12-2026: Test-only InternalsVisibleTo for Umbraco.Automate.Slack.Tests.Integration added to Umbraco.Automate.OpenIddict.Core.csproj and Umbraco.Automate.Slack.csproj; no production behaviour change (change-build, task 3, agent)
- 21-12-2026: Kept the OpenIddict.Core `InternalsVisibleTo` despite it marking OpenIddict as changed in CI (a package build with nothing functional in it); the alternative is reflection into internals, and the line can be dropped before merge (issue-resolve runner, whole-change review, agent)
- 21-12-2026: No new package: real ASP.NET Core host via FrameworkReference, outbound HTTP faked with a DelegatingHandler added to every HttpClientFactory client (OpenIddict replaces the primary handler in post-configure) (change-build, task 3, agent)

## Follow-ups

- The Slack integration test host copies the OpenIddict client setup from
  `UmbracoBuilderExtensions` and `SlackComposer` by hand, so a later change to the production
  wiring wouldn't reach the test. Share the registration (as `AddOpenIddictDbContext` already
  does for the DbContext) so the test exercises it. Needs a production refactor; not for this patch.

## Log

PR: https://github.com/umbraco/Umbraco.Automate/pull/695

Demo site: not used. A Slack OAuth sign-in needs a live Slack app; the real-entry-point check
is task 3's refresh grant through `OpenIddictClientService` with Slack's endpoints faked.

- Task 1: `b9e0d258`. No demo-site path (no live Slack app); the 12 new ExtractUserAccessToken tests pass via dotnet test --filter, Slack slnx builds, root slnx lists the new project; reviewer PASS
- Task 2: `a338c05b`. Handler tests via dotnet test --filter SlackOAuthHandlers: 24 passed (12 new); removing the fix made the 3 rotation-on tests fail; Slack slnx builds; pre-review checks clean; reviewer PASS round 1. No demo-site or live-Slack path; the end-to-end pipeline check is task 3.
- Task 3: `d43b54c0`. Real entry point: new Slack.Tests.Integration hosts the real OAuthChallengeController + OAuthCallbackController on Kestrel with OpenIddict's real handler chain, real OAuthCredentialsService and repository on in-memory SQLite, Slack's HTTP (discovery, JWKS, oauth.v2.access) faked; 4 tests pass via dotnet test --filter-free project run (Slack unit 24 pass). Before (pre-fix 01d8dc69 handler swapped in): rotation-on callback stored RefreshToken null (ExpiresUtc null with it) and the refresh test got null token; rotation-off and bot+user stayed green. After (HEAD handler): all 4 green, row stores user token, refresh token, ExpiresUtc ~now+12h; refresh grant sent grant_type=refresh_token with the old token and updated the row. Reviewer PASS round 1. Not run: a live Slack app (real Slack responses and real token expiry); no demo site
- Finish: root `Umbraco.Automate.slnx` builds (0 errors); Slack unit 24 + integration 4 and OpenIddict unit 137 pass; whole-change review PASS (reviewer also ran the Slack tests 3 times and simulated the package-mode pack: only the Slack nupkg, test projects not packed).

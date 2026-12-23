# Renew an OAuth token when the service rejects it

> **Status:** Shipped in #803 into `v18/dev`. Three follow-ups are still open (below); the v19 and v17 ports are #804 and #805.

Branch `v18/feature/oauth-refresh-rejected-token`, cut from `v18/dev`. Source: tracker issue #653.

## Problem

Automate renews an OAuth access token only when the stored expiry is close. A credential that
has a refresh token but no expiry is therefore never renewed. Once the service stops accepting
the access token, every step on that connection fails until someone authenticates it again, even
though the refresh token could have renewed it. The same goes for a token the service withdraws
before its stated expiry.

## Repro

A live Slack workspace can't be used, so the Slack integration test host stands in: the real
OpenIddict client, credentials service, repository, connection type and action, with only Slack's
HTTP endpoints faked.

1. Store a Slack credential with an access token, a refresh token and no expiry.
2. Make the fake Slack answer that access token with `ok: false`, `error: token_expired`, and
   answer a refresh grant with a new access token.
3. Run the Send Slack Message action, and test the connection.
4. Expected: Automate refreshes once, sends again with the new token, and both succeed. Actual:
   both fail, and no refresh request is ever sent.

## Cause

- `Umbraco.Automate.OpenIddict/src/Umbraco.Automate.OpenIddict.Core/Credentials/OAuthCredentialsService.cs:75`:
  a null `ExpiresUtc` counts as "still valid", and expiry is the only thing that starts a refresh.
- Nothing tells the credentials service that a token was rejected. `SendMessageAction` and
  `SlackConnectionType.ValidateAsync` each send the request themselves and treat the rejection as
  the final answer.
- Same area, fixed here: two parallel steps that find a token close to expiry each send the same
  refresh token. A service whose refresh tokens work once, as Slack's do, refuses the second.

## Approach

Act on the service's real answer instead of guessing a lifetime.

- `IOAuthCredentialsService.RefreshAccessTokenAsync(id, rejectedAccessToken, ct)` renews the
  credential only when the stored token is still the rejected one, and otherwise returns the token
  somebody else already stored. It's a default interface method that returns null, so existing
  implementations compile and behave as before.
- Every refresh, forced or near expiry, goes through one shared task per credential and token. It
  isn't tied to a caller's cancellation or database scope: once the service has accepted a
  one-time refresh token, the new tokens have to be stored whatever happens to the step that asked.
- `OAuthConnectionTypeBase.SendWithAccessTokenAsync` sends a request with the credential's token. When
  `IsAccessTokenRejectedAsync` says the token was rejected (by default HTTP 401), it refreshes once
  and sends once more. It takes a factory for the request, not a request, so the body is built
  again for the second attempt. When the refresh gives nothing, the caller gets the original response.
- Slack answers 200 with `ok: false`, so its override reads `error`: `token_expired` and
  `invalid_auth` lead to a refresh. `token_revoked`, `account_inactive` and `not_authed` don't,
  because a refresh can't fix those.
- The Slack action reaches the connection type through `ConfiguredConnection.ConnectionType`, so
  its constructor doesn't change.

The other option, an assumed lifetime for tokens without one, adds a setting and guesses what the
service does. It was turned down on the issue.

## Tasks

- [x] Add `RefreshAccessTokenAsync` to the credentials service, with one refresh in flight per
      credential and token, shared with the near-expiry refresh. Unit tests.
- [x] Add `SendWithAccessTokenAsync` and `IsAccessTokenRejectedAsync` to `OAuthConnectionTypeBase`.
      Unit tests.
- [x] Use it in Slack's Send Message action and connection test, with Slack's own rejection check.
      Integration tests in the Slack test host, starting from the Repro.

## Out of scope

- A configurable default lifetime for tokens without an expiry (turned down on the issue).
- Refreshing `UserAccessToken` in a bot and user connection: nothing reads it today.
- One refresh across several servers: sharing is per process. See Decisions.
- What the editor reads when a token can't be renewed: the service's own error, as today.

## Decisions

Choices made during the build that this file left open. Dated, with who decided.

- 23-12-2026: The near-expiry refresh goes through the same shared refresh as the forced one. It had the
  same problem: two steps could use one refresh token twice (change-build, agent)
- 23-12-2026: A cancelled step stops waiting, but the refresh it started still finishes and is stored. So
  the refresh runs on its own, outside the step's cancellation and Umbraco scope. Cancelling during a
  refresh now cancels the step, where it used to report an expired token (change-build, agent)
- 23-12-2026: Several servers can still use the same refresh token at once. The one that loses reads the
  credential again and uses the token the winner stored. If the winner hasn't stored it yet, that one step
  fails and the next one works. No lock across servers (change-build, agent)
- 23-12-2026: A rejected `UserAccessToken` is never answered with the bot token: the refresh returns
  nothing (change-build, agent)
- 23-12-2026: `SendMessageAction` keeps its `IOAuthCredentialsService` constructor parameter, now unused,
  so existing callers compile. It needs the built-in `SlackConnectionType`: a site that registered its own
  type under the alias `slack` now gets an error naming both types (change-build, agent)
- 23-12-2026: Test-only `InternalsVisibleTo` for `Umbraco.Automate.Slack.Tests.Integration` in
  `Umbraco.Automate.Core.csproj`, because `ConfiguredConnection` can't be built outside Core. The Slack test
  host moved from a shared in-memory database to a SQLite file per test, so steps can run in parallel
  (change-build, agent)

## Follow-ups

- `ActionTestHarness.WithConnection` always gives the action a mocked connection type, so a provider's
  action that calls `SendWithAccessTokenAsync` can't be tested with it. Add an overload that takes the
  connection type.
- UmbracoDocs, "Create a Custom OAuth Connection Type" (17, 18 and 19): show
  `SendWithAccessTokenAsync` in the example action.
- Release: `Umbraco.Automate.Slack` now needs the `Umbraco.Automate.OpenIddict` release that carries
  this, so its floor in `Directory.Packages.props` has to go up in the release commit. With an older
  OpenIddict package, sending a Slack message fails with a missing method.

## Log

Demo site: this worktree's `demos/v18` site on port 44302, with a composer in the gitignored site that
answers every call to slack.com.

- Task 1: `e4aa5e0e`. OpenIddict unit tests, 153 pass.
- Task 2: `e4aa5e0e`, in the same commit: the base class and the service only make sense together.
- Task 3: `ea73628e`. Slack integration tests: 3 repro tests failed before the fix, 20 pass after. With the
  sharing switched off, the three concurrency and cancellation tests fail.
- Demo site before: once the token was rejected, the run failed with `Slack API error: token_expired`, **Test
  connection** failed the same way, and no refresh was sent. After: two runs started together both
  completed on one refresh, and **Test connection** succeeded. With the refresh token revoked too, both
  still show Slack's `token_expired`.
- Review: PASS, six suggestions. Five taken in the commit after `ea73628e`, the harness overload is a follow-up.
- Not run: a real Slack workspace, several servers, SQL Server.

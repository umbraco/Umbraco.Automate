using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.OpenIddict.Credentials;
using Umbraco.Automate.OpenIddict.Credentials.Persistence;

namespace Umbraco.Automate.Slack.Tests.Integration;

/// <summary>
/// Drives the Slack OAuth sign-in and token refresh through OpenIddict's real handler chain, the real
/// OAuth controllers and the real credentials service, with only Slack's HTTP endpoints faked, then reads
/// what landed in <c>umbracoAutomateOpenIddictCredentials</c>.
/// </summary>
public class SlackOAuthFlowTests
{
    private static readonly TimeSpan Rotation = TimeSpan.FromHours(12);

    private const string UserOnlyRotationOn = """
        {
          "ok": true,
          "app_id": "A1",
          "authed_user": {
            "id": "U1",
            "scope": "search:read,chat:write",
            "access_token": "xoxe.xoxp-1-user",
            "refresh_token": "xoxe-1-user-refresh",
            "expires_in": 43200,
            "token_type": "user"
          },
          "team": { "id": "T1", "name": "Acme" }
        }
        """;

    private const string UserOnlyRotationOff = """
        {
          "ok": true,
          "app_id": "A1",
          "authed_user": {
            "id": "U1",
            "scope": "search:read,chat:write",
            "access_token": "xoxp-1-user",
            "token_type": "user"
          },
          "team": { "id": "T1", "name": "Acme" }
        }
        """;

    private const string BotAndUserRotationOn = """
        {
          "ok": true,
          "app_id": "A1",
          "access_token": "xoxe.xoxb-1-bot",
          "token_type": "bot",
          "scope": "chat:write",
          "bot_user_id": "UB1",
          "refresh_token": "xoxe-1-bot-refresh",
          "expires_in": 43200,
          "authed_user": {
            "id": "U1",
            "scope": "search:read",
            "access_token": "xoxe.xoxp-1-user",
            "refresh_token": "xoxe-1-user-refresh",
            "expires_in": 43200,
            "token_type": "user"
          },
          "team": { "id": "T1", "name": "Acme" }
        }
        """;

    [Fact]
    public async Task UserOnlyWithRotation_StoresTheUserTokensRefreshTokenAndExpiry()
    {
        await using var host = await SlackOAuthTestHost.StartAsync(botScopes: [], userScopes: ["search:read", "chat:write"]);
        host.Slack.TokenResponseJson = UserOnlyRotationOn;

        await SignInAsync(host);

        var row = SingleRow(host);
        row.Provider.ShouldBe("Slack");
        row.AccessToken.ShouldBe("xoxe.xoxp-1-user");
        row.RefreshToken.ShouldBe("xoxe-1-user-refresh");
        row.ExpiresUtc.ShouldNotBeNull();
        row.ExpiresUtc!.Value.ShouldBe(DateTime.UtcNow + Rotation, tolerance: TimeSpan.FromMinutes(2));
        row.UserAccessToken.ShouldBeNull();
        row.AccountLabel.ShouldBe("Acme");
    }

    [Fact]
    public async Task UserOnlyWithoutRotation_StoresNoRefreshTokenOrExpiry()
    {
        await using var host = await SlackOAuthTestHost.StartAsync(botScopes: [], userScopes: ["search:read", "chat:write"]);
        host.Slack.TokenResponseJson = UserOnlyRotationOff;

        await SignInAsync(host);

        var row = SingleRow(host);
        row.AccessToken.ShouldBe("xoxp-1-user");
        row.RefreshToken.ShouldBeNull();
        row.ExpiresUtc.ShouldBeNull();
    }

    [Fact]
    public async Task BotAndUserWithRotation_KeepsTheBotTokensRefreshTokenAndExpiry()
    {
        await using var host = await SlackOAuthTestHost.StartAsync(botScopes: ["chat:write"], userScopes: ["search:read"]);
        host.Slack.TokenResponseJson = BotAndUserRotationOn;

        await SignInAsync(host);

        var row = SingleRow(host);
        row.AccessToken.ShouldBe("xoxe.xoxb-1-bot");
        row.RefreshToken.ShouldBe("xoxe-1-bot-refresh");
        row.ExpiresUtc.ShouldNotBeNull();
        row.ExpiresUtc!.Value.ShouldBe(DateTime.UtcNow + Rotation, tolerance: TimeSpan.FromMinutes(2));
        row.UserAccessToken.ShouldBe("xoxe.xoxp-1-user");
    }

    [Fact]
    public async Task ExpiredUserOnlyCredential_IsRenewedFromTheTopLevelRefreshResponse()
    {
        await using var host = await SlackOAuthTestHost.StartAsync(botScopes: [], userScopes: ["search:read", "chat:write"]);
        host.Slack.TokenResponseJson = UserOnlyRotationOn;
        await SignInAsync(host);
        var id = SingleRow(host).Id;

        // Age the stored token past its expiry, as 12 hours would.
        await using (var db = host.CreateDbContext())
        {
            var entity = db.OAuthCredentials.Single(c => c.Id == id);
            entity.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Slack answers a refresh grant with the new user token at the top level.
        host.Slack.TokenResponseJson = """
            {
              "ok": true,
              "access_token": "xoxe.xoxp-new",
              "refresh_token": "xoxe-1-new",
              "expires_in": 43200,
              "token_type": "user"
            }
            """;

        var service = host.Services.GetRequiredService<IOAuthCredentialsService>();
        var token = await service.GetValidAccessTokenAsync(id);

        token.ShouldBe("xoxe.xoxp-new");

        var refreshRequest = host.Slack.TokenRequests.Last();
        refreshRequest.Form["grant_type"].ShouldBe("refresh_token");
        refreshRequest.Form["refresh_token"].ShouldBe("xoxe-1-user-refresh");

        var row = SingleRow(host);
        row.AccessToken.ShouldBe("xoxe.xoxp-new");
        row.RefreshToken.ShouldBe("xoxe-1-new");
        row.ExpiresUtc.ShouldNotBeNull();
        row.ExpiresUtc!.Value.ShouldBe(DateTime.UtcNow + Rotation, tolerance: TimeSpan.FromMinutes(2));
    }

    /// <summary>
    /// Challenge for Slack, follow the redirect's <c>state</c> and request-forgery cookie back to the
    /// callback with an authorization code, as the browser would after Slack's consent screen.
    /// </summary>
    private static async Task SignInAsync(SlackOAuthTestHost host)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = host.BaseAddress,
        };

        var challenge = await client.GetAsync("/umbraco/automate/oauth/challenge/Slack");
        challenge.StatusCode.ShouldBe(HttpStatusCode.Redirect, host.Log.Text);

        var authorize = challenge.Headers.Location!;
        authorize.Host.ShouldBe("slack.com");
        authorize.AbsolutePath.ShouldBe("/oauth/v2/authorize");
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        state.ShouldNotBeNullOrEmpty();

        var cookies = challenge.Headers.TryGetValues("Set-Cookie", out var setCookies)
            ? string.Join("; ", setCookies.Select(c => c.Split(';')[0]))
            : string.Empty;

        var callback = new HttpRequestMessage(
            HttpMethod.Get,
            $"/umbraco/automate/oauth/callback/slack?code=test-code&state={Uri.EscapeDataString(state)}");
        callback.Headers.Add("Cookie", cookies);

        var response = await client.SendAsync(callback);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body + host.Log.Text + string.Join("\n", host.Slack.Requests.Select(r => $"{r.Method} {r.Uri} {r.Body}")));
        body.ShouldNotContain("Authentication failed", Case.Insensitive, host.Log.Text);

        // The code exchange went to Slack's V2 endpoint, with the secret in the body.
        var tokenRequest = host.Slack.TokenRequests.Single();
        tokenRequest.Form["grant_type"].ShouldBe("authorization_code");
        tokenRequest.Form["code"].ShouldBe("test-code");
        tokenRequest.Form["client_secret"].ShouldBe("test-client-secret");
    }

    private static OAuthCredentialsEntity SingleRow(SlackOAuthTestHost host)
    {
        using var db = host.CreateDbContext();
        return db.OAuthCredentials.AsEnumerable().Single();
    }
}

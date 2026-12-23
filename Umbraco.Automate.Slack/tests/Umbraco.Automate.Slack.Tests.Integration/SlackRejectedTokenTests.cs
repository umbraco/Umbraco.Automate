using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Slack.Actions;

namespace Umbraco.Automate.Slack.Tests.Integration;

/// <summary>
/// What happens when Slack rejects a stored access token that Automate still considers valid (see
/// <see href="https://github.com/umbraco/Umbraco.Automate/issues/653"/>). Runs the real Send Slack Message
/// action and connection test, down to OpenIddict's refresh grant, with only Slack's endpoints faked.
/// </summary>
public class SlackRejectedTokenTests
{
    private const string RefreshedJson = """
        {
          "ok": true,
          "access_token": "token-2",
          "refresh_token": "refresh-2",
          "expires_in": 43200,
          "token_type": "bot"
        }
        """;

    [Theory]
    [InlineData("token_expired")]
    [InlineData("invalid_auth")]
    public async Task SendMessage_WhenSlackRejectsATokenWithNoExpiry_RefreshesOnceAndSendsAgain(string error)
    {
        await using var host = await StartAsync();
        host.Slack.RejectionError = error;
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");

        var result = await host.SendMessageAsync(id);

        result.Status.ShouldBe(ActionResultStatus.Success, result.Exception?.Message + host.Log.Text);
        result.OutputData.ShouldBeOfType<SendMessageOutput>().Ts.ShouldBe("1.1");

        host.Slack.TokenRequests.Single().Form["refresh_token"].ShouldBe("refresh-1");
        host.Slack.ApiRequests.Select(r => r.AccessToken).ShouldBe(["token-1", "token-2"]);

        // The message has to be in both requests: a body that was read once can't be sent again.
        host.Slack.ApiRequests.Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("text").GetString())
            .ShouldBe(["Hello", "Hello"]);

        var row = await host.GetStoredCredentialAsync(id);
        row.AccessToken.ShouldBe("token-2");
        row.RefreshToken.ShouldBe("refresh-2");
        row.ExpiresUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task TestConnection_WhenSlackRejectsATokenWithNoExpiry_RefreshesOnceAndSucceeds()
    {
        await using var host = await StartAsync();
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");

        var result = await host.TestConnectionAsync(id);

        result.Status.ShouldBe(ConnectionValidationStatus.Success, result.Message + host.Log.Text);
        result.Message.ShouldBe("Connected to Acme as @automate.");
        host.Slack.TokenRequests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("token_revoked")]
    [InlineData("account_inactive")]
    [InlineData("not_authed")]
    [InlineData("channel_not_found")]
    public async Task SendMessage_WhenARefreshCannotFixSlacksError_FailsWithThatErrorAndDoesNotRefresh(string error)
    {
        await using var host = await StartAsync();
        host.Slack.RejectionError = error;
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");

        var result = await host.SendMessageAsync(id);

        result.Exception.ShouldNotBeNull().Message.ShouldBe($"Slack API error: {error}");
        host.Slack.TokenRequests.ShouldBeEmpty();
        host.Slack.ApiRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SendMessage_WhenTwoStepsAreRejectedAtTheSameMoment_RefreshesOnceForBoth()
    {
        await using var host = await StartAsync();
        AcceptEachRefreshTokenOnce(host);
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");

        // Hold both rejections back until both steps have sent their request with the old token.
        var bothSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        host.Slack.BeforeApiResponse = async request =>
        {
            if (request.AccessToken != "token-1")
            {
                return;
            }

            if (Interlocked.Increment(ref sent) == 2)
            {
                bothSent.SetResult();
            }

            await bothSent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };

        var results = await Task.WhenAll(host.SendMessageAsync(id), host.SendMessageAsync(id));

        results.ShouldAllBe(r => r.Status == ActionResultStatus.Success, host.Log.Text);
        host.Slack.TokenRequests.Count.ShouldBe(1);
        (await host.GetStoredCredentialAsync(id)).AccessToken.ShouldBe("token-2");
    }

    [Fact]
    public async Task SendMessage_WhenTwoStepsFindTheTokenExpired_RefreshesOnceForBoth()
    {
        await using var host = await StartAsync();
        AcceptEachRefreshTokenOnce(host);
        var id = await host.StoreCredentialAsync("token-1", "refresh-1", expiresUtc: DateTime.UtcNow.AddMinutes(-1));

        var results = await Task.WhenAll(host.SendMessageAsync(id), host.SendMessageAsync(id));

        results.ShouldAllBe(r => r.Status == ActionResultStatus.Success, host.Log.Text);
        host.Slack.TokenRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task WhenTheRefreshFails_SlacksOriginalErrorIsReportedAndTheCredentialIsUntouched()
    {
        await using var host = await StartAsync();
        host.Slack.TokenResponseJson = """{"ok":false,"error":"invalid_refresh_token"}""";
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");

        var sent = await host.SendMessageAsync(id);
        var tested = await host.TestConnectionAsync(id);

        sent.Exception.ShouldNotBeNull().Message.ShouldBe("Slack API error: token_expired");
        tested.Message.ShouldBe("Slack rejected the access token: token_expired.");
        host.Slack.ApiRequests.Select(r => r.AccessToken).ShouldBe(["token-1", "token-1"]);

        var row = await host.GetStoredCredentialAsync(id);
        row.AccessToken.ShouldBe("token-1");
        row.RefreshToken.ShouldBe("refresh-1");
    }

    [Fact]
    public async Task SendMessage_WhenAnotherServerUsedTheRefreshTokenFirst_SendsWithTheTokenItStored()
    {
        await using var host = await StartAsync();
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");
        host.Slack.TokenResponder = async _ =>
        {
            await using var db = host.CreateDbContext();
            var entity = db.OAuthCredentials.Single(c => c.Id == id);
            entity.AccessToken = "token-2";
            entity.RefreshToken = "refresh-2";
            await db.SaveChangesAsync();
            return """{"ok":false,"error":"invalid_refresh_token"}""";
        };

        var result = await host.SendMessageAsync(id);

        result.Status.ShouldBe(ActionResultStatus.Success, result.Exception?.Message);
        (await host.GetStoredCredentialAsync(id)).RefreshToken.ShouldBe("refresh-2");
    }

    [Fact]
    public async Task SendMessage_WhenThereIsNoRefreshToken_FailsWithSlacksError()
    {
        await using var host = await StartAsync();
        var id = await host.StoreCredentialAsync("token-1", refreshToken: null);

        var result = await host.SendMessageAsync(id);

        result.Exception.ShouldNotBeNull().Message.ShouldBe("Slack API error: token_expired");
        host.Slack.TokenRequests.ShouldBeEmpty();
        host.Log.Text.ShouldNotContain("Failed to refresh");
    }

    [Fact]
    public async Task SendMessage_WhenTheNewTokenIsRejectedToo_StopsAfterOneRetry()
    {
        await using var host = await StartAsync();
        host.Slack.AcceptedAccessTokens.Clear();
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");

        var result = await host.SendMessageAsync(id);

        result.Exception.ShouldNotBeNull().Message.ShouldBe("Slack API error: token_expired");
        host.Slack.TokenRequests.Count.ShouldBe(1);
        host.Slack.ApiRequests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ARefreshResponseWithoutRefreshTokenOrExpiry_KeepsTheRefreshTokenForTheNextRejection()
    {
        await using var host = await StartAsync();
        host.Slack.TokenResponseJson = """{"ok":true,"access_token":"token-2","token_type":"bot"}""";
        var id = await host.StoreCredentialAsync("token-1", "refresh-1", expiresUtc: DateTime.UtcNow.AddHours(6));

        (await host.SendMessageAsync(id)).Status.ShouldBe(ActionResultStatus.Success, host.Log.Text);

        var row = await host.GetStoredCredentialAsync(id);
        row.AccessToken.ShouldBe("token-2");
        row.RefreshToken.ShouldBe("refresh-1");
        row.ExpiresUtc.ShouldBeNull();

        host.Slack.AcceptedAccessTokens.Clear();
        host.Slack.AcceptedAccessTokens["token-3"] = true;
        host.Slack.TokenResponseJson = """{"ok":true,"access_token":"token-3","token_type":"bot"}""";

        (await host.SendMessageAsync(id)).Status.ShouldBe(ActionResultStatus.Success, host.Log.Text);
    }

    [Fact]
    public async Task SendMessage_InABotAndUserConnection_RefreshesTheBotTokenAndKeepsTheUserToken()
    {
        await using var host = await StartAsync();
        var id = await host.StoreCredentialAsync("token-1", "refresh-1", userAccessToken: "user-1");

        (await host.SendMessageAsync(id)).Status.ShouldBe(ActionResultStatus.Success, host.Log.Text);

        var row = await host.GetStoredCredentialAsync(id);
        row.AccessToken.ShouldBe("token-2");
        row.UserAccessToken.ShouldBe("user-1");
    }

    [Fact]
    public async Task SendMessage_WhenCancelledDuringTheRefresh_StopsAtOnceButStoresTheNewTokens()
    {
        await using var host = await StartAsync();
        var id = await host.StoreCredentialAsync("token-1", "refresh-1");
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Slack.TokenResponder = async _ =>
        {
            refreshStarted.TrySetResult();
            await releaseRefresh.Task;
            return RefreshedJson;
        };
        using var cancellation = new CancellationTokenSource();

        var step = host.SendMessageAsync(id, cancellation.Token);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => step);

        // The next step joins the refresh that is still running, instead of using the refresh token again.
        var next = host.SendMessageAsync(id);
        releaseRefresh.SetResult();

        (await next).Status.ShouldBe(ActionResultStatus.Success, host.Log.Text);
        host.Slack.TokenRequests.Count.ShouldBe(1);
        (await host.GetStoredCredentialAsync(id)).RefreshToken.ShouldBe("refresh-2");
    }

    /// <summary>Makes the fake refuse a refresh token it has seen before, as Slack does.</summary>
    private static void AcceptEachRefreshTokenOnce(SlackOAuthTestHost host)
    {
        var used = new ConcurrentDictionary<string, bool>();
        host.Slack.TokenResponder = async request =>
        {
            // Long enough for a second refresh to overlap this one, if there is one.
            await Task.Delay(200);
            return used.TryAdd(request.Form["refresh_token"]!, true)
                ? RefreshedJson
                : """{"ok":false,"error":"invalid_refresh_token"}""";
        };
    }

    private static async Task<SlackOAuthTestHost> StartAsync()
    {
        var host = await SlackOAuthTestHost.StartAsync(botScopes: ["chat:write"], userScopes: []);
        host.Slack.TokenResponseJson = RefreshedJson;
        host.Slack.AcceptedAccessTokens["token-2"] = true;
        return host;
    }
}

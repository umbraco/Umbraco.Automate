using global::OpenIddict.Abstractions;
using global::OpenIddict.Client.WebIntegration;
using Umbraco.Automate.Slack.Configuration;
using static global::OpenIddict.Client.OpenIddictClientEvents;
using OAuthProperties = Umbraco.Automate.OpenIddict.Constants.OAuthProperties;

namespace Umbraco.Automate.Slack.Tests.Unit.Configuration;

/// <summary>
/// Pins how <see cref="SlackOAuthHandlers.ExtractUserAccessToken"/> reads Slack's non-standard
/// V2 token response (user token under <c>authed_user</c>, comma-separated scopes, team name).
/// </summary>
public class SlackOAuthHandlersExtractUserAccessTokenTests
{
    private const string BotAndUserResponse = """
        {
          "ok": true,
          "access_token": "xoxb-bot",
          "scope": "chat:write,channels:read",
          "team": { "name": "Acme" },
          "authed_user": { "id": "U1", "access_token": "xoxp-user", "scope": "search:read,users:read" }
        }
        """;

    private const string UserOnlyResponse = """
        {
          "ok": true,
          "team": { "name": "Acme" },
          "authed_user": { "id": "U1", "access_token": "xoxp-user", "scope": "search:read,users:read" }
        }
        """;

    private static string UserOnlyWith(string authedUserFields) => $$"""
        { "ok": true, "authed_user": { "id": "U1", "access_token": "xoxp-user", {{authedUserFields}} } }
        """;

    private static async Task<ProcessAuthenticationContext> RunAsync(
        string? json,
        string? backchannelAccessToken = null,
        string? providerType = null,
        string? grantType = null,
        string? refreshToken = null,
        DateTimeOffset? expirationDate = null)
    {
        var context = SlackOAuthTestContext.Create(
            json, providerType, grantType, backchannelAccessToken, refreshToken, expirationDate);
        await new SlackOAuthHandlers.ExtractUserAccessToken().HandleAsync(context);
        return context;
    }

    [Fact]
    public async Task GivenBotAndUserTokens_WhenHandled_ThenUserTokenIsStoredAsProperty()
    {
        var context = await RunAsync(BotAndUserResponse, backchannelAccessToken: "xoxb-bot");

        context.Properties[OAuthProperties.UserAccessToken].ShouldBe("xoxp-user");
    }

    [Fact]
    public async Task GivenBotAndUserTokens_WhenHandled_ThenBackchannelAccessTokenIsUnchanged()
    {
        var context = await RunAsync(BotAndUserResponse, backchannelAccessToken: "xoxb-bot");

        context.BackchannelAccessToken.ShouldBe("xoxb-bot");
    }

    [Fact]
    public async Task GivenUserOnlyToken_WhenHandled_ThenUserTokenIsPromotedToBackchannelAccessToken()
    {
        var context = await RunAsync(UserOnlyResponse);

        context.BackchannelAccessToken.ShouldBe("xoxp-user");
    }

    [Fact]
    public async Task GivenUserOnlyToken_WhenHandled_ThenNoUserAccessTokenPropertyIsSet()
    {
        var context = await RunAsync(UserOnlyResponse);

        context.Properties.ContainsKey(OAuthProperties.UserAccessToken).ShouldBeFalse();
    }

    [Fact]
    public async Task GivenBotFlow_WhenHandled_ThenScopesAreTopLevelScopeWithSpaces()
    {
        var context = await RunAsync(BotAndUserResponse, backchannelAccessToken: "xoxb-bot");

        context.Properties[OAuthProperties.Scopes].ShouldBe("chat:write channels:read");
    }

    [Fact]
    public async Task GivenUserOnlyFlow_WhenHandled_ThenScopesAreAuthedUserScopeWithSpaces()
    {
        var context = await RunAsync(UserOnlyResponse);

        context.Properties[OAuthProperties.Scopes].ShouldBe("search:read users:read");
    }

    [Fact]
    public async Task GivenTeamName_WhenHandled_ThenItIsStoredAsAccountLabel()
    {
        var context = await RunAsync(BotAndUserResponse, backchannelAccessToken: "xoxb-bot");

        context.Properties[OAuthProperties.AccountLabel].ShouldBe("Acme");
    }

    [Fact]
    public async Task GivenNonSlackRegistration_WhenHandled_ThenNothingIsChanged()
    {
        var context = await RunAsync(UserOnlyResponse, providerType: "Github");

        context.Properties.ShouldBeEmpty();
    }

    [Fact]
    public async Task GivenNonSlackRegistration_WhenHandled_ThenBackchannelAccessTokenIsNotPromoted()
    {
        var context = await RunAsync(UserOnlyResponse, providerType: "Github");

        context.BackchannelAccessToken.ShouldBeNull();
    }

    [Fact]
    public async Task GivenGrantTypeIsNotAuthorizationCode_WhenHandled_ThenNothingIsChanged()
    {
        var context = await RunAsync(UserOnlyResponse, grantType: OpenIddictConstants.GrantTypes.RefreshToken);

        context.Properties.ShouldBeEmpty();
    }

    [Fact]
    public async Task GivenGrantTypeIsNotAuthorizationCode_WhenHandled_ThenBackchannelAccessTokenIsNotPromoted()
    {
        var context = await RunAsync(UserOnlyResponse, grantType: OpenIddictConstants.GrantTypes.RefreshToken);

        context.BackchannelAccessToken.ShouldBeNull();
    }

    [Fact]
    public async Task GivenNoTokenResponse_WhenHandled_ThenNothingIsChanged()
    {
        var context = await RunAsync(null);

        context.Properties.ShouldBeEmpty();
    }

    [Fact]
    public async Task GivenUserOnlyWithRotation_WhenHandled_ThenRefreshTokenIsPromoted()
    {
        var context = await RunAsync(UserOnlyWith(""" "refresh_token": "xoxe-1-refresh", "expires_in": 43200 """));

        context.RefreshToken.ShouldBe("xoxe-1-refresh");
    }

    [Fact]
    public async Task GivenUserOnlyWithRotation_WhenHandled_ThenExpirationIsNowPlusExpiresIn()
    {
        var context = await RunAsync(UserOnlyWith(""" "refresh_token": "xoxe-1-refresh", "expires_in": 43200 """));

        context.BackchannelAccessTokenExpirationDate.ShouldBe(SlackOAuthTestContext.FixedNow.AddSeconds(43200));
    }

    [Fact]
    public async Task GivenUserOnlyWithStringExpiresIn_WhenHandled_ThenExpirationIsNowPlusExpiresIn()
    {
        var context = await RunAsync(UserOnlyWith(""" "refresh_token": "xoxe-1-refresh", "expires_in": "43200" """));

        context.BackchannelAccessTokenExpirationDate.ShouldBe(SlackOAuthTestContext.FixedNow.AddSeconds(43200));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("\"soon\"")]
    public async Task GivenUserOnlyWithUnusableExpiresIn_WhenHandled_ThenNoExpirationIsSet(string expiresIn)
    {
        var context = await RunAsync(UserOnlyWith($""" "expires_in": {expiresIn} """));

        context.BackchannelAccessTokenExpirationDate.ShouldBeNull();
    }

    [Fact]
    public async Task GivenUserOnlyWithoutRotation_WhenHandled_ThenRefreshTokenIsNull()
    {
        var context = await RunAsync(UserOnlyResponse);

        context.RefreshToken.ShouldBeNull();
    }

    [Fact]
    public async Task GivenUserOnlyWithoutRotation_WhenHandled_ThenExpirationIsNull()
    {
        var context = await RunAsync(UserOnlyResponse);

        context.BackchannelAccessTokenExpirationDate.ShouldBeNull();
    }

    private const string BotAndRotatingUserResponse = """
        {
          "ok": true,
          "access_token": "xoxb-bot",
          "authed_user": { "id": "U1", "access_token": "xoxp-user", "refresh_token": "xoxe-1-user", "expires_in": 100 }
        }
        """;

    [Fact]
    public async Task GivenBotAndUserTokens_WhenHandled_ThenBotRefreshTokenIsKept()
    {
        var context = await RunAsync(
            BotAndRotatingUserResponse, backchannelAccessToken: "xoxb-bot", refreshToken: "xoxe-1-bot");

        context.RefreshToken.ShouldBe("xoxe-1-bot");
    }

    [Fact]
    public async Task GivenBotAndUserTokens_WhenHandled_ThenBotExpirationIsKept()
    {
        var botExpiry = SlackOAuthTestContext.FixedNow.AddHours(12);

        var context = await RunAsync(
            BotAndRotatingUserResponse, backchannelAccessToken: "xoxb-bot", expirationDate: botExpiry);

        context.BackchannelAccessTokenExpirationDate.ShouldBe(botExpiry);
    }

    [Fact]
    public async Task GivenBotOnlyResponse_WhenHandled_ThenRefreshTokenIsUnchanged()
    {
        var context = await RunAsync(
            """{ "ok": true, "access_token": "xoxb-bot" }""",
            backchannelAccessToken: "xoxb-bot", refreshToken: "xoxe-1-bot");

        context.RefreshToken.ShouldBe("xoxe-1-bot");
    }

    [Fact]
    public async Task GivenBotOnlyResponse_WhenHandled_ThenExpirationIsUnchanged()
    {
        var botExpiry = SlackOAuthTestContext.FixedNow.AddHours(12);

        var context = await RunAsync(
            """{ "ok": true, "access_token": "xoxb-bot" }""",
            backchannelAccessToken: "xoxb-bot", expirationDate: botExpiry);

        context.BackchannelAccessTokenExpirationDate.ShouldBe(botExpiry);
    }
}

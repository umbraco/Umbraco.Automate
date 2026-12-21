using global::OpenIddict.Abstractions;
using global::OpenIddict.Client.WebIntegration;
using Umbraco.Automate.Slack.Configuration;
using global::OpenIddict.Client;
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

    private static async Task<OpenIddictClientEvents.ProcessAuthenticationContext> RunAsync(
        string? json,
        string? backchannelAccessToken = null,
        string providerType = OpenIddictClientWebIntegrationConstants.ProviderTypes.Slack,
        string grantType = OpenIddictConstants.GrantTypes.AuthorizationCode)
    {
        var context = SlackOAuthTestContext.Create(json, providerType, grantType, backchannelAccessToken);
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
}

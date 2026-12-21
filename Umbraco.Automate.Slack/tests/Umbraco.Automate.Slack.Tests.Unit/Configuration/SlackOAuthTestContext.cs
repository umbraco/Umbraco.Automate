using System.Text.Json;
using OpenIddict.Abstractions;
using OpenIddict.Client;
using OpenIddict.Client.WebIntegration;
using static OpenIddict.Client.OpenIddictClientEvents;

namespace Umbraco.Automate.Slack.Tests.Unit.Configuration;

/// <summary>
/// Builds <see cref="ProcessAuthenticationContext"/> instances for the Slack OAuth handler tests,
/// with just enough transaction state for the handlers to run outside the OpenIddict pipeline.
/// </summary>
internal static class SlackOAuthTestContext
{
    public static ProcessAuthenticationContext Create(
        string? tokenResponseJson,
        string providerType = OpenIddictClientWebIntegrationConstants.ProviderTypes.Slack,
        string grantType = OpenIddictConstants.GrantTypes.AuthorizationCode,
        string? backchannelAccessToken = null)
    {
        var transaction = new OpenIddictClientTransaction
        {
            Options = new OpenIddictClientOptions(),
        };

        var context = new ProcessAuthenticationContext(transaction)
        {
            Registration = new OpenIddictClientRegistration { ProviderType = providerType },
            GrantType = grantType,
            BackchannelAccessToken = backchannelAccessToken,
            TokenResponse = tokenResponseJson is null
                ? null
                : JsonSerializer.Deserialize<OpenIddictResponse>(tokenResponseJson),
        };

        return context;
    }
}

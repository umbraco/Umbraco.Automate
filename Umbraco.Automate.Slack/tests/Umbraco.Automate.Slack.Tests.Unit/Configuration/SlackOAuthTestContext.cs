using System.Text.Json;
using global::OpenIddict.Abstractions;
using global::OpenIddict.Client;
using global::OpenIddict.Client.WebIntegration;
using static global::OpenIddict.Client.OpenIddictClientEvents;

namespace Umbraco.Automate.Slack.Tests.Unit.Configuration;

/// <summary>
/// Builds <see cref="ProcessAuthenticationContext"/> instances for the Slack OAuth handler tests,
/// with just enough transaction state for the handlers to run outside the OpenIddict pipeline.
/// </summary>
internal static class SlackOAuthTestContext
{
    public static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    public static ProcessAuthenticationContext Create(
        string? tokenResponseJson,
        string? providerType = null,
        string? grantType = null,
        string? backchannelAccessToken = null,
        string? refreshToken = null,
        DateTimeOffset? backchannelAccessTokenExpirationDate = null)
    {
        var transaction = new OpenIddictClientTransaction
        {
            Options = new OpenIddictClientOptions { TimeProvider = new FixedTimeProvider(FixedNow) },
        };

        var context = new ProcessAuthenticationContext(transaction)
        {
            Registration = new OpenIddictClientRegistration { ProviderType = providerType ?? OpenIddictClientWebIntegrationConstants.ProviderTypes.Slack },
            GrantType = grantType ?? OpenIddictConstants.GrantTypes.AuthorizationCode,
            BackchannelAccessToken = backchannelAccessToken,
            RefreshToken = refreshToken,
            BackchannelAccessTokenExpirationDate = backchannelAccessTokenExpirationDate,
            TokenResponse = tokenResponseJson is null
                ? null
                : JsonSerializer.Deserialize<OpenIddictResponse>(tokenResponseJson),
        };

        return context;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

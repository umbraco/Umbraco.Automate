using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.OpenIddict.Credentials;

namespace Umbraco.Automate.OpenIddict.ConnectionTypes;

/// <summary>
/// Base class for OAuth-based connection types that use OpenIddict Client WebIntegration.
/// Provider packages derive from this and register their OpenIddict provider in a Composer.
/// </summary>
/// <typeparam name="TSettings">The settings POCO type containing an <c>OAuthCredentialsId</c> field.</typeparam>
public abstract class OAuthConnectionTypeBase<TSettings> : ConnectionTypeBase<TSettings>, IOAuthConnectionType
    where TSettings : class, new()
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OAuthConnectionTypeBase{TSettings}"/> class.
    /// </summary>
    protected OAuthConnectionTypeBase(
        ConnectionTypeInfrastructure infrastructure,
        IOAuthCredentialsService credentialsService)
        : base(infrastructure)
    {
        CredentialsService = credentialsService;
    }

    /// <summary>
    /// Gets the OpenIddict provider name as defined in the WebIntegration registration
    /// (e.g. <c>"Slack"</c>, <c>"GitHub"</c>).
    /// </summary>
    public abstract string ProviderName { get; }

    /// <summary>
    /// Gets an optional URL to documentation describing how to obtain this provider's OAuth
    /// application credentials. Override to point at the provider's app-registration page
    /// (e.g. Slack's "Your Apps" page). Defaults to <c>null</c> (no link shown).
    /// </summary>
    public virtual string? SetupDocsUrl => null;

    /// <summary>
    /// Gets the credentials service — exposed to derived provider types so they can perform
    /// additional provider-specific checks (e.g. calling a <c>/me</c> endpoint) on top of
    /// the base "can we resolve a valid access token" check.
    /// </summary>
    protected IOAuthCredentialsService CredentialsService { get; }

    /// <summary>
    /// Validates the OAuth credential by asking the credentials service for a valid access token
    /// (which refreshes transparently if needed). Provider packages can override to add their own
    /// follow-up check — e.g. calling the provider's identity endpoint.
    /// </summary>
    public override async Task<ConnectionValidationResult> ValidateAsync(
        object? settings,
        CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            return ConnectionValidationResult.Failure("Connection settings are missing.");
        }

        if (!TryReadCredentialsId(settings, out var credentialsId))
        {
            return ConnectionValidationResult.Failure(
                $"Settings for '{Name}' do not expose an OAuthCredentialsId property.");
        }

        if (credentialsId is null || credentialsId == Guid.Empty)
        {
            return ConnectionValidationResult.Failure(
                $"No {ProviderName} account has been authenticated for this connection.");
        }

        string? token;
        try
        {
            token = await CredentialsService.GetValidAccessTokenAsync(credentialsId.Value, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ConnectionValidationResult.Failure(
                $"Failed to resolve a {ProviderName} access token.",
                [ex.Message]);
        }

        if (string.IsNullOrEmpty(token))
        {
            return ConnectionValidationResult.Failure(
                $"The {ProviderName} access token is expired or revoked. Reconnect the account.");
        }

        return ConnectionValidationResult.Success(
            $"{ProviderName} access token is valid.");
    }

    /// <summary>
    /// Sends a request to the external service with the credential's access token as the bearer token. When
    /// the service rejects the token (see <see cref="IsAccessTokenRejectedAsync"/>), the token is refreshed
    /// once and the request is sent once more, so a token that stopped working before its known expiry, or
    /// that has none, doesn't need the account authenticated again.
    /// </summary>
    /// <param name="credentialsId">The credential ID from the connection settings.</param>
    /// <param name="httpClient">The client to send with. It must not set its own <c>Authorization</c> header.</param>
    /// <param name="createRequest">
    /// Builds the request. Called once per attempt, and must return a new request with new content each
    /// time, because a request that was sent can't be sent again. Any <c>Authorization</c> header is replaced.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// The service's response, which the caller disposes. It is the original rejection when the token could
    /// not be refreshed. Null when there is no valid access token to send, in which case nothing was sent
    /// and the account must be authenticated again.
    /// </returns>
    /// <remarks>Don't call this inside an open Umbraco scope: a refresh can't join its transaction.</remarks>
    public async Task<HttpResponseMessage?> SendWithAccessTokenAsync(
        Guid credentialsId,
        HttpClient httpClient,
        Func<HttpRequestMessage> createRequest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(createRequest);

        var accessToken = await CredentialsService.GetValidAccessTokenAsync(credentialsId, cancellationToken);
        if (string.IsNullOrEmpty(accessToken))
        {
            return null;
        }

        var response = await SendAsync(accessToken);
        string? newAccessToken;
        try
        {
            if (!await IsAccessTokenRejectedAsync(response, cancellationToken))
            {
                return response;
            }

            newAccessToken = await CredentialsService.RefreshAccessTokenAsync(credentialsId, accessToken, cancellationToken);
        }
        catch
        {
            response.Dispose();
            throw;
        }

        if (string.IsNullOrEmpty(newAccessToken))
        {
            return response;
        }

        response.Dispose();
        return await SendAsync(newAccessToken);

        async Task<HttpResponseMessage> SendAsync(string token)
        {
            using var request = createRequest();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await httpClient.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// Decides whether a response means the service rejected the access token, and a new one could help.
    /// Defaults to HTTP 401. Override it for a service that reports a rejected token another way, such as an
    /// error code in the body. Return false for a rejection that a refresh can't fix.
    /// </summary>
    /// <param name="response">
    /// The response. The caller of <see cref="SendWithAccessTokenAsync"/> reads it afterwards, so read the
    /// body with <see cref="HttpContent.ReadAsStringAsync(CancellationToken)"/>, which can be repeated, and
    /// not as a stream.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    protected virtual ValueTask<bool> IsAccessTokenRejectedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => ValueTask.FromResult(response.StatusCode == HttpStatusCode.Unauthorized);

    /// <summary>
    /// Reads the <c>OAuthCredentialsId</c> property off the settings POCO by convention.
    /// The name matches <c>SlackConnectionSettings.OAuthCredentialsId</c> — the established
    /// shape in provider packages that derive from this base.
    /// </summary>
    private static bool TryReadCredentialsId(object settings, out Guid? credentialsId)
    {
        const string propertyName = "OAuthCredentialsId";

        var property = settings.GetType().GetProperty(
            propertyName,
            BindingFlags.Public | BindingFlags.Instance);

        if (property is null || property.PropertyType != typeof(Guid?))
        {
            credentialsId = null;
            return false;
        }

        credentialsId = (Guid?)property.GetValue(settings);
        return true;
    }
}

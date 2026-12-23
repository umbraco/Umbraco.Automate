using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using OpenIddict.Client;

namespace Umbraco.Automate.OpenIddict.Credentials;

/// <summary>
/// Default implementation of <see cref="IOAuthCredentialsService"/>.
/// Handles credentials CRUD and transparent token refresh via OpenIddict Client.
/// </summary>
internal sealed class OAuthCredentialsService : IOAuthCredentialsService
{
    /// <summary>
    /// Buffer before token expiry at which a refresh is triggered.
    /// </summary>
    private static readonly TimeSpan ExpiryBuffer = TimeSpan.FromMinutes(5);

    private readonly IOAuthCredentialsRepository _repository;
    private readonly OpenIddictClientService _clientService;
    private readonly ILogger<OAuthCredentialsService> _logger;

    /// <summary>
    /// The refreshes now running, by credential and the access token each one replaces. Callers that need
    /// the same token replaced share one refresh, because some services (Slack, for one) accept a refresh
    /// token only once.
    /// </summary>
    private readonly ConcurrentDictionary<(Guid CredentialsId, string StaleAccessToken), Lazy<Task<string?>>> _refreshesInFlight = new();

    public OAuthCredentialsService(
        IOAuthCredentialsRepository repository,
        OpenIddictClientService clientService,
        ILogger<OAuthCredentialsService> logger)
    {
        _repository = repository;
        _clientService = clientService;
        _logger = logger;
    }

    public Task<OAuthCredentials?> GetCredentialsAsync(Guid id, CancellationToken cancellationToken = default)
        => _repository.GetAsync(id, cancellationToken);

    public async Task<OAuthCredentials> CreateCredentialsAsync(OAuthCredentials credentials, CancellationToken cancellationToken = default)
    {
        if (credentials.Id == Guid.Empty)
        {
            credentials.Id = Guid.NewGuid();
        }

        credentials.DateCreated = DateTime.UtcNow;
        credentials.DateModified = DateTime.UtcNow;

        if (credentials.ExpiresUtc is not null && string.IsNullOrEmpty(credentials.RefreshToken))
        {
            _logger.LogWarning(
                "OAuth credentials {CredentialsId} for provider {Provider} have an expiry ({ExpiresUtc}) but no refresh token. The token will become unusable after expiry",
                credentials.Id, credentials.Provider, credentials.ExpiresUtc);
        }

        return await _repository.SaveAsync(credentials, cancellationToken);
    }

    public async Task UpdateCredentialsAsync(OAuthCredentials credentials, CancellationToken cancellationToken = default)
    {
        credentials.DateModified = DateTime.UtcNow;
        await _repository.SaveAsync(credentials, cancellationToken);
    }

    public Task<IReadOnlyList<Guid>> GetCredentialIdsNotModifiedSinceAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
        => _repository.GetIdsNotModifiedSinceAsync(cutoffUtc, cancellationToken);

    public Task DeleteCredentialsAsync(Guid id, CancellationToken cancellationToken = default)
        => _repository.DeleteAsync(id, cancellationToken).AsTask();

    public async Task<string?> GetValidAccessTokenAsync(Guid credentialsId, CancellationToken cancellationToken = default)
    {
        var credentials = await _repository.GetAsync(credentialsId, cancellationToken);
        if (credentials is null)
        {
            return null;
        }

        // Token is still valid (with buffer).
        if (credentials.ExpiresUtc is null || credentials.ExpiresUtc > DateTime.UtcNow.Add(ExpiryBuffer))
        {
            return credentials.AccessToken;
        }

        // Token expired — attempt refresh if we have a refresh token.
        if (string.IsNullOrEmpty(credentials.RefreshToken))
        {
            _logger.LogWarning(
                "OAuth credentials {CredentialsId} for provider {Provider} have expired and no refresh token is available",
                credentialsId, credentials.Provider);
            return null;
        }

        return await RefreshSharedAsync(credentialsId, credentials.AccessToken, cancellationToken);
    }

    public Task<string?> RefreshAccessTokenAsync(Guid credentialsId, string rejectedAccessToken, CancellationToken cancellationToken = default)
        => RefreshSharedAsync(credentialsId, rejectedAccessToken, cancellationToken);

    private async Task<string?> RefreshSharedAsync(Guid credentialsId, string staleAccessToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var refresh = _refreshesInFlight.GetOrAdd(
            (credentialsId, staleAccessToken),
            key => new Lazy<Task<string?>>(() => StartDetachedRefresh(key.CredentialsId, key.StaleAccessToken)));

        // Cancelling only stops this caller waiting, never the refresh itself.
        return await refresh.Value.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Runs the refresh apart from the caller that happened to start it. Once the service has accepted the
    /// refresh token, the new tokens must be stored even if that caller is cancelled or rolls back its
    /// Umbraco scope, so neither its cancellation token nor its ambient transaction reaches the refresh.
    /// </summary>
    private Task<string?> StartDetachedRefresh(Guid credentialsId, string staleAccessToken)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(RunAsync);
        }

        async Task<string?> RunAsync()
        {
            try
            {
                return await RefreshIfStaleAsync(credentialsId, staleAccessToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to refresh OAuth token for credentials {CredentialsId}", credentialsId);
                return null;
            }
            finally
            {
                _refreshesInFlight.TryRemove((credentialsId, staleAccessToken), out _);
            }
        }
    }

    private async Task<string?> RefreshIfStaleAsync(Guid credentialsId, string staleAccessToken)
    {
        var credentials = await _repository.GetAsync(credentialsId);
        if (credentials is null)
        {
            return null;
        }

        if (credentials.AccessToken != staleAccessToken)
        {
            // Renewed since the caller read it. The user token is never renewed, and handing out the main
            // token in its place would make the caller act as somebody else.
            return credentials.UserAccessToken == staleAccessToken ? null : credentials.AccessToken;
        }

        if (string.IsNullOrEmpty(credentials.RefreshToken))
        {
            return null;
        }

        OpenIddictClientModels.RefreshTokenAuthenticationResult result;
        try
        {
            result = await _clientService.AuthenticateWithRefreshTokenAsync(
                new OpenIddictClientModels.RefreshTokenAuthenticationRequest
                {
                    ProviderName = credentials.Provider,
                    RefreshToken = credentials.RefreshToken,
                });
        }
        catch (Exception ex)
        {
            // Another server may have used the refresh token first and stored the new tokens already.
            var current = await _repository.GetAsync(credentialsId);
            if (current is not null && current.AccessToken != staleAccessToken)
            {
                return current.AccessToken;
            }

            _logger.LogWarning(
                ex,
                "Failed to refresh OAuth token for credentials {CredentialsId} (provider {Provider})",
                credentials.Id, credentials.Provider);
            return null;
        }

        if (string.IsNullOrEmpty(result.AccessToken))
        {
            _logger.LogWarning(
                "Token refresh for credentials {CredentialsId} (provider {Provider}) returned no access token",
                credentials.Id, credentials.Provider);
            return null;
        }

        credentials.AccessToken = result.AccessToken;
        credentials.RefreshToken = result.RefreshToken ?? credentials.RefreshToken;
        credentials.ExpiresUtc = result.AccessTokenExpirationDate?.UtcDateTime;
        credentials.DateModified = DateTime.UtcNow;

        try
        {
            await _repository.SaveAsync(credentials);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Refreshed the OAuth token for credentials {CredentialsId} (provider {Provider}), but the new tokens could not be stored. The account may have to be authenticated again",
                credentials.Id, credentials.Provider);
            return null;
        }

        _logger.LogInformation(
            "Successfully refreshed OAuth token for credentials {CredentialsId} (provider {Provider})",
            credentials.Id, credentials.Provider);

        return credentials.AccessToken;
    }
}

file static class BoolTaskExtensions
{
    public static Task AsTask(this Task<bool> task) => task;
}

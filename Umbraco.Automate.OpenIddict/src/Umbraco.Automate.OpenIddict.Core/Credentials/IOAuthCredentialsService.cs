namespace Umbraco.Automate.OpenIddict.Credentials;

/// <summary>
/// Service for managing OAuth credentials — tokens obtained via OpenIddict Client flows.
/// </summary>
public interface IOAuthCredentialsService
{
    /// <summary>
    /// Gets credentials by unique ID.
    /// </summary>
    Task<OAuthCredentials?> GetCredentialsAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates new credentials from a completed OAuth flow.
    /// </summary>
    Task<OAuthCredentials> CreateCredentialsAsync(OAuthCredentials credentials, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates existing credentials (e.g. after token refresh).
    /// </summary>
    Task UpdateCredentialsAsync(OAuthCredentials credentials, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes credentials (e.g. when disconnecting an OAuth account).
    /// </summary>
    Task DeleteCredentialsAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the IDs of credentials that were neither created nor modified (e.g. by a token refresh) at or
    /// after <paramref name="cutoffUtc"/>. Used to find abandoned authentications to clean up; callers must
    /// still exclude credentials that a connection refers to.
    /// </summary>
    /// <remarks>
    /// The default implementation returns no IDs, so a custom implementation that does not override it
    /// never has credentials cleaned up.
    /// </remarks>
    // TODO (V19): Remove the default implementation.
    Task<IReadOnlyList<Guid>> GetCredentialIdsNotModifiedSinceAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<Guid>>([]);

    /// <summary>
    /// Gets a valid access token for the credentials, refreshing if expired.
    /// Returns null if the credentials don't exist or the token cannot be refreshed.
    /// </summary>
    /// <remarks>
    /// Don't call this inside an open Umbraco scope. A refresh stores the new tokens on its own connection,
    /// so on SQLite it can't save while the caller's scope holds the write lock.
    /// </remarks>
    Task<string?> GetValidAccessTokenAsync(Guid credentialsId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a new access token after the external service rejected the current one, whatever its stored
    /// expiry says. Connection types usually don't call this themselves: see
    /// <c>OAuthConnectionTypeBase.SendWithAccessTokenAsync</c>.
    /// </summary>
    /// <param name="credentialsId">The credential ID.</param>
    /// <param name="rejectedAccessToken">
    /// The access token the service rejected. The credentials are only refreshed while this is still the
    /// stored token. If another caller has renewed them in the meantime, the new token is returned as is.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops this caller waiting. A refresh that has started still completes and is stored, because the
    /// service may already have used up the refresh token.
    /// </param>
    /// <returns>
    /// The new access token, or null if there is none: the credentials don't exist, they have no refresh
    /// token, the refresh failed, or the rejected token is the
    /// <see cref="OAuthCredentials.UserAccessToken"/>, which can't be refreshed.
    /// </returns>
    /// <remarks>
    /// The default implementation returns null, so with a custom implementation that does not override it
    /// a rejected token stays rejected. Don't call this inside an open Umbraco scope, for the reason given at
    /// <see cref="GetValidAccessTokenAsync"/>.
    /// </remarks>
    // TODO (V20): Remove the default implementation.
    Task<string?> RefreshAccessTokenAsync(Guid credentialsId, string rejectedAccessToken, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);
}

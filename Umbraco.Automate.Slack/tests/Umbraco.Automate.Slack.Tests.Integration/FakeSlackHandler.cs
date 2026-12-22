using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Umbraco.Automate.Slack.Tests.Integration;

/// <summary>
/// Stands in for slack.com: answers OpenIddict's discovery and key requests and serves a configurable
/// <c>oauth.v2.access</c> response, recording every request it sees. Nothing leaves the process.
/// </summary>
internal sealed class FakeSlackHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();

    /// <summary>
    /// A throwaway public RSA key. OpenIddict refuses a discovery document whose key set is empty, but no
    /// identity token is ever issued or validated in these flows (Slack's V2 token response has none).
    /// </summary>
    private static readonly string SigningKeySet = CreateKeySet();

    private static string CreateKeySet()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var parameters = rsa.ExportParameters(includePrivateParameters: false);
        var key = new
        {
            kty = "RSA",
            use = "sig",
            alg = "RS256",
            kid = "test-key",
            n = WebEncoders.Base64UrlEncode(parameters.Modulus!),
            e = WebEncoders.Base64UrlEncode(parameters.Exponent!),
        };

        return System.Text.Json.JsonSerializer.Serialize(new { keys = new[] { key } });
    }

    /// <summary>Gets or sets the JSON body returned for <c>oauth.v2.access</c>.</summary>
    public string TokenResponseJson { get; set; } = """{"ok":false,"error":"not_configured"}""";

    public IReadOnlyList<RecordedRequest> Requests => [.. _requests];

    public IReadOnlyList<RecordedRequest> TokenRequests =>
        [.. _requests.Where(r => r.Uri.AbsolutePath == "/api/oauth.v2.access")];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue(new RecordedRequest(request.Method, uri, body));

        return uri.AbsolutePath switch
        {
            "/.well-known/openid-configuration" => Json("""
                {
                  "issuer": "https://slack.com",
                  "authorization_endpoint": "https://slack.com/openid/connect/authorize",
                  "token_endpoint": "https://slack.com/api/openid.connect.token",
                  "userinfo_endpoint": "https://slack.com/api/openid.connect.userInfo",
                  "jwks_uri": "https://slack.com/openid/connect/keys",
                  "response_types_supported": ["code"],
                  "subject_types_supported": ["public"],
                  "id_token_signing_alg_values_supported": ["RS256"],
                  "grant_types_supported": ["authorization_code", "refresh_token"],
                  "token_endpoint_auth_methods_supported": ["client_secret_post", "client_secret_basic"],
                  "scopes_supported": ["openid", "profile", "email"]
                }
                """),
            "/openid/connect/keys" => Json(SigningKeySet),
            "/api/oauth.v2.access" => Json(TokenResponseJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body)
    {
        /// <summary>Gets the form-encoded body as key/value pairs (token endpoint requests).</summary>
        public IReadOnlyDictionary<string, string?> Form =>
            QueryHelpers.ParseQuery(Body).ToDictionary(p => p.Key, p => (string?)p.Value.ToString());
    }
}

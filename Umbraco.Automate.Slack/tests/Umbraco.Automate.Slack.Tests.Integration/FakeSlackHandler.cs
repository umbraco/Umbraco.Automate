using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Umbraco.Automate.Slack.Tests.Integration;

/// <summary>
/// Stands in for slack.com: answers OpenIddict's discovery and key requests and serves a configurable
/// <c>oauth.v2.access</c> response, recording every request it sees. The two Web API methods Automate
/// calls (<c>chat.postMessage</c> and <c>auth.test</c>) accept only the tokens in
/// <see cref="AcceptedAccessTokens"/>. Nothing leaves the process.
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

    /// <summary>
    /// Gets or sets what answers an <c>oauth.v2.access</c> request instead of <see cref="TokenResponseJson"/>,
    /// for tests that need to hold the answer back or give each request its own.
    /// </summary>
    public Func<RecordedRequest, Task<string>>? TokenResponder { get; set; }

    /// <summary>Gets the access tokens the Web API methods accept.</summary>
    public ConcurrentDictionary<string, bool> AcceptedAccessTokens { get; } = new();

    /// <summary>Gets or sets the <c>error</c> the Web API methods answer any other access token with.</summary>
    public string RejectionError { get; set; } = "token_expired";

    /// <summary>Gets or sets a hook that runs before a Web API method answers, to line requests up.</summary>
    public Func<RecordedRequest, Task>? BeforeApiResponse { get; set; }

    public IReadOnlyList<RecordedRequest> Requests => [.. _requests];

    public IReadOnlyList<RecordedRequest> TokenRequests =>
        [.. _requests.Where(r => r.Uri.AbsolutePath == "/api/oauth.v2.access")];

    /// <summary>Gets the requests to <c>chat.postMessage</c> and <c>auth.test</c>.</summary>
    public IReadOnlyList<RecordedRequest> ApiRequests =>
        [.. _requests.Where(r => r.Uri.AbsolutePath is "/api/chat.postMessage" or "/api/auth.test")];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(request.Method, uri, body, request.Headers.Authorization?.Parameter);
        _requests.Enqueue(recorded);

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
            "/api/oauth.v2.access" => Json(TokenResponder is null ? TokenResponseJson : await TokenResponder(recorded)),
            "/api/chat.postMessage" => await AnswerApiAsync(recorded, """{"ok":true,"channel":"C1","ts":"1.1"}"""),
            "/api/auth.test" => await AnswerApiAsync(recorded, """{"ok":true,"team":"Acme","user":"automate"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    // Slack's Web API answers a rejected token with HTTP 200 and an error code in the body.
    private async Task<HttpResponseMessage> AnswerApiAsync(RecordedRequest request, string successJson)
    {
        var accepted = request.AccessToken is not null && AcceptedAccessTokens.ContainsKey(request.AccessToken);
        if (BeforeApiResponse is not null)
        {
            await BeforeApiResponse(request);
        }

        return Json(accepted ? successJson : $$"""{"ok":false,"error":"{{RejectionError}}"}""");
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body, string? AccessToken = null)
    {
        /// <summary>Gets the form-encoded body as key/value pairs (token endpoint requests).</summary>
        public IReadOnlyDictionary<string, string?> Form =>
            QueryHelpers.ParseQuery(Body).ToDictionary(p => p.Key, p => (string?)p.Value.ToString());
    }
}

using System.Net;
using System.Text;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.OpenIddict.ConnectionTypes;
using Umbraco.Automate.OpenIddict.Credentials;

namespace Umbraco.Automate.OpenIddict.Tests.Unit;

public class OAuthConnectionTypeBaseSendTests
{
    private static readonly Guid CredentialsId = Guid.NewGuid();

    private readonly Mock<IOAuthCredentialsService> _credentialsService = new();
    private readonly ScriptedHandler _handler = new();

    public OAuthConnectionTypeBaseSendTests()
        => _credentialsService.Setup(s => s.GetValidAccessTokenAsync(CredentialsId, It.IsAny<CancellationToken>()))
            .ReturnsAsync("token-1");

    [Fact]
    public async Task ReturnsTheResponse_WithoutRefreshing_WhenTheTokenIsAccepted()
    {
        using var response = await SendAsync(new TestConnectionType(_credentialsService.Object));

        response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
        _handler.Requests.ShouldBe([("token-1", "body 1")]);
        VerifyRefreshes(Times.Never());
    }

    [Fact]
    public async Task RefreshesAndSendsANewRequest_WhenTheServiceAnswers401()
    {
        _handler.Rejected.Add("token-1");
        SetupRefresh("token-2");

        using var response = await SendAsync(new TestConnectionType(_credentialsService.Object));

        response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
        _handler.Requests.ShouldBe([("token-1", "body 1"), ("token-2", "body 2")]);
    }

    [Fact]
    public async Task SendsAtMostTwice_WhenTheNewTokenIsRejectedToo()
    {
        _handler.Rejected.UnionWith(["token-1", "token-2"]);
        SetupRefresh("token-2");

        using var response = await SendAsync(new TestConnectionType(_credentialsService.Object));

        response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _handler.Requests.Count.ShouldBe(2);
        VerifyRefreshes(Times.Once());
    }

    [Fact]
    public async Task ReturnsTheRejection_StillReadable_WhenTheTokenCannotBeRefreshed()
    {
        _handler.Rejected.Add("token-1");
        SetupRefresh(null);

        using var response = await SendAsync(new TestConnectionType(_credentialsService.Object));

        response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).ShouldBe("answer to token-1");
        _handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ReturnsNull_WithoutSending_WhenThereIsNoValidToken()
    {
        _credentialsService.Setup(s => s.GetValidAccessTokenAsync(CredentialsId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        (await SendAsync(new TestConnectionType(_credentialsService.Object))).ShouldBeNull();

        _handler.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task DoesNotRefresh_ForOtherFailures(HttpStatusCode status)
    {
        _handler.Rejected.Add("token-1");
        _handler.RejectionStatus = status;

        using var response = await SendAsync(new TestConnectionType(_credentialsService.Object));

        response.ShouldNotBeNull().StatusCode.ShouldBe(status);
        VerifyRefreshes(Times.Never());
    }

    [Fact]
    public async Task UsesTheConnectionTypesOwnRejectionCheck()
    {
        _handler.Rejected.Add("token-1");
        _handler.RejectionStatus = HttpStatusCode.Forbidden;
        SetupRefresh("token-2");

        using var response = await SendAsync(new ForbiddenMeansRejected(_credentialsService.Object));

        response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PassesCancellationOn_WhenCancelledDuringTheRefresh()
    {
        _handler.Rejected.Add("token-1");
        _credentialsService
            .Setup(s => s.RefreshAccessTokenAsync(CredentialsId, "token-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(
            () => SendAsync(new TestConnectionType(_credentialsService.Object)));

        _handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ReturnsTheRejection_WithACredentialsServiceWrittenBeforeRefreshAccessTokenAsync()
    {
        _handler.Rejected.Add("token-1");

        using var response = await SendAsync(new TestConnectionType(new OlderCredentialsService()));

        response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _handler.Requests.Count.ShouldBe(1);
    }

    private async Task<HttpResponseMessage?> SendAsync(OAuthConnectionTypeBase<TestSettings> connectionType)
    {
        using var client = new HttpClient(_handler, disposeHandler: false);
        var attempt = 0;

        return await connectionType.SendWithAccessTokenAsync(
            CredentialsId,
            client,
            () => new HttpRequestMessage(HttpMethod.Post, "https://service.example/things")
            {
                // A stream can be read once, so this only works when each attempt gets its own content.
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes($"body {++attempt}"))),
            },
            CancellationToken.None);
    }

    private void SetupRefresh(string? newToken)
        => _credentialsService
            .Setup(s => s.RefreshAccessTokenAsync(CredentialsId, "token-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(newToken);

    private void VerifyRefreshes(Times times)
        => _credentialsService.Verify(
            s => s.RefreshAccessTokenAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            times);

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public HashSet<string> Rejected { get; } = [];

        public HttpStatusCode RejectionStatus { get; set; } = HttpStatusCode.Unauthorized;

        public List<(string? Token, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Authorization.ShouldNotBeNull().Scheme.ShouldBe("Bearer");
            var token = request.Headers.Authorization.Parameter!;
            Requests.Add((token, await request.Content!.ReadAsStringAsync(cancellationToken)));

            return new HttpResponseMessage(Rejected.Contains(token) ? RejectionStatus : HttpStatusCode.OK)
            {
                Content = new StringContent($"answer to {token}"),
            };
        }
    }

    public sealed class TestSettings
    {
        public Guid? OAuthCredentialsId { get; set; }
    }

    [ConnectionType("test-oauth", "Test OAuth")]
    private sealed class TestConnectionType(IOAuthCredentialsService credentialsService)
        : OAuthConnectionTypeBase<TestSettings>(new ConnectionTypeInfrastructure(Mock.Of<IEditableModelResolver>()), credentialsService)
    {
        public override string ProviderName => "TestProvider";
    }

    [ConnectionType("test-oauth-forbidden", "Test OAuth")]
    private sealed class ForbiddenMeansRejected(IOAuthCredentialsService credentialsService)
        : OAuthConnectionTypeBase<TestSettings>(new ConnectionTypeInfrastructure(Mock.Of<IEditableModelResolver>()), credentialsService)
    {
        public override string ProviderName => "TestProvider";

        protected override ValueTask<bool> IsAccessTokenRejectedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
            => ValueTask.FromResult(response.StatusCode == HttpStatusCode.Forbidden);
    }

    /// <summary>Implements only what the interface required before RefreshAccessTokenAsync was added.</summary>
    private sealed class OlderCredentialsService : IOAuthCredentialsService
    {
        public Task<OAuthCredentials?> GetCredentialsAsync(Guid id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<OAuthCredentials> CreateCredentialsAsync(OAuthCredentials credentials, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateCredentialsAsync(OAuthCredentials credentials, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteCredentialsAsync(Guid id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> GetCredentialIdsNotModifiedSinceAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> GetValidAccessTokenAsync(Guid credentialsId, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("token-1");
    }
}

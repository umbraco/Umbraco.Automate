using Microsoft.Extensions.Logging;
using OpenIddict.Client;
using Umbraco.Automate.OpenIddict.Credentials;

namespace Umbraco.Automate.OpenIddict.Tests.Unit;

public class OAuthCredentialsServiceTests
{
    private readonly Mock<IOAuthCredentialsRepository> _repo = new();
    private readonly OAuthCredentialsService _service;

    public OAuthCredentialsServiceTests()
    {
        var clientService = new OpenIddictClientService(Mock.Of<IServiceProvider>());
        _service = new OAuthCredentialsService(
            _repo.Object,
            clientService,
            Mock.Of<ILogger<OAuthCredentialsService>>());
    }

    [Fact]
    public async Task GetCredentialsAsync_DelegatesToRepository()
    {
        var id = Guid.NewGuid();
        var credentials = new OAuthCredentials { Id = id, Provider = "Slack", AccessToken = "tok" };
        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(credentials);

        var result = await _service.GetCredentialsAsync(id);

        result.ShouldNotBeNull();
        result.Provider.ShouldBe("Slack");
    }

    [Fact]
    public async Task CreateCredentialsAsync_AssignsIdWhenEmpty()
    {
        var credentials = new OAuthCredentials { Provider = "GitHub", AccessToken = "tok" };
        _repo.Setup(r => r.SaveAsync(It.IsAny<OAuthCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OAuthCredentials c, CancellationToken _) => c);

        var result = await _service.CreateCredentialsAsync(credentials);

        result.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task CreateCredentialsAsync_PreservesExistingId()
    {
        var id = Guid.NewGuid();
        var credentials = new OAuthCredentials { Id = id, Provider = "GitHub", AccessToken = "tok" };
        _repo.Setup(r => r.SaveAsync(It.IsAny<OAuthCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OAuthCredentials c, CancellationToken _) => c);

        var result = await _service.CreateCredentialsAsync(credentials);

        result.Id.ShouldBe(id);
    }

    [Fact]
    public async Task GetValidAccessTokenAsync_ReturnsToken_WhenNotExpired()
    {
        var id = Guid.NewGuid();
        var credentials = new OAuthCredentials
        {
            Id = id,
            Provider = "Slack",
            AccessToken = "valid-token",
            ExpiresUtc = DateTime.UtcNow.AddHours(1),
        };
        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(credentials);

        var token = await _service.GetValidAccessTokenAsync(id);

        token.ShouldBe("valid-token");
    }

    [Fact]
    public async Task GetValidAccessTokenAsync_ReturnsToken_WhenNoExpiry()
    {
        var id = Guid.NewGuid();
        var credentials = new OAuthCredentials
        {
            Id = id,
            Provider = "Slack",
            AccessToken = "no-expiry-token",
            ExpiresUtc = null,
        };
        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(credentials);

        var token = await _service.GetValidAccessTokenAsync(id);

        token.ShouldBe("no-expiry-token");
    }

    [Fact]
    public async Task GetValidAccessTokenAsync_ReturnsNull_WhenExpiredWithNoRefreshToken()
    {
        var id = Guid.NewGuid();
        var credentials = new OAuthCredentials
        {
            Id = id,
            Provider = "Slack",
            AccessToken = "expired-token",
            ExpiresUtc = DateTime.UtcNow.AddMinutes(-10),
            RefreshToken = null,
        };
        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(credentials);

        var token = await _service.GetValidAccessTokenAsync(id);

        token.ShouldBeNull();
    }

    [Fact]
    public async Task GetValidAccessTokenAsync_ReturnsNull_WhenCredentialsNotFound()
    {
        _repo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OAuthCredentials?)null);

        var token = await _service.GetValidAccessTokenAsync(Guid.NewGuid());

        token.ShouldBeNull();
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_ReturnsTheStoredToken_WhenItIsNoLongerTheRejectedOne()
    {
        var id = SetupCredentials(accessToken: "new", refreshToken: "refresh");

        (await _service.RefreshAccessTokenAsync(id, "old")).ShouldBe("new");

        _repo.Verify(r => r.SaveAsync(It.IsAny<OAuthCredentials>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_ReturnsNull_WhenTheRejectedTokenIsTheUserToken()
    {
        // The main (bot) token must not stand in for a rejected user token.
        var id = SetupCredentials(accessToken: "bot", refreshToken: "refresh", userAccessToken: "user");

        (await _service.RefreshAccessTokenAsync(id, "user")).ShouldBeNull();
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_ReturnsNull_WhenThereIsNoRefreshToken()
    {
        var id = SetupCredentials(accessToken: "token", refreshToken: null);

        (await _service.RefreshAccessTokenAsync(id, "token")).ShouldBeNull();
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_ReturnsNull_WhenCredentialsNotFound()
        => (await _service.RefreshAccessTokenAsync(Guid.NewGuid(), "token")).ShouldBeNull();

    [Fact]
    public async Task RefreshAccessTokenAsync_ReturnsNull_WhenTheDatabaseFails()
    {
        // The caller still holds the service's own answer, which says more than a database error would.
        _repo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database is locked"));

        (await _service.RefreshAccessTokenAsync(Guid.NewGuid(), "token")).ShouldBeNull();
    }

    [Fact]
    public async Task RefreshAccessTokenAsync_RunsOutsideTheCallersExecutionContext()
    {
        // An ambient Umbraco scope lives in the execution context. If it reached the refresh, rolling it
        // back would lose tokens the service has already issued.
        var ambient = new AsyncLocal<string?> { Value = "caller's scope" };
        var seen = "not called";
        _repo.Setup(r => r.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => seen = ambient.Value)
            .ReturnsAsync((OAuthCredentials?)null);

        await _service.RefreshAccessTokenAsync(Guid.NewGuid(), "token");

        seen.ShouldBeNull();
        ambient.Value.ShouldBe("caller's scope");
    }

    private Guid SetupCredentials(string accessToken, string? refreshToken, string? userAccessToken = null)
    {
        var id = Guid.NewGuid();
        _repo.Setup(r => r.GetAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new OAuthCredentials
            {
                Id = id,
                Provider = "Slack",
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                UserAccessToken = userAccessToken,
            });

        return id;
    }

    [Fact]
    public async Task DeleteCredentialsAsync_DelegatesToRepository()
    {
        var id = Guid.NewGuid();
        _repo.Setup(r => r.DeleteAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await _service.DeleteCredentialsAsync(id);

        _repo.Verify(r => r.DeleteAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateCredentialsAsync_SetsDateModified()
    {
        var credentials = new OAuthCredentials
        {
            Id = Guid.NewGuid(),
            Provider = "Slack",
            AccessToken = "updated-token",
            DateModified = DateTime.UtcNow.AddDays(-1),
        };
        _repo.Setup(r => r.SaveAsync(It.IsAny<OAuthCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OAuthCredentials c, CancellationToken _) => c);

        var before = DateTime.UtcNow;
        await _service.UpdateCredentialsAsync(credentials);

        credentials.DateModified.ShouldBeGreaterThanOrEqualTo(before);
    }
}

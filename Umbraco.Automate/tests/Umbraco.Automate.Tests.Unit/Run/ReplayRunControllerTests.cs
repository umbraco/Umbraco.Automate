using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Testing.Builders;
using Umbraco.Automate.Web.Api.Management.Run.Controllers;

namespace Umbraco.Automate.Tests.Unit.Run;

public class ReplayRunControllerTests
{
    private readonly Mock<IAutomationService> _automationService = new();
    private readonly Mock<IAutomationRunService> _runService = new();
    private readonly Mock<IAuthorizationService> _authorizationService = new();
    private readonly Mock<IAutomationExecutor> _executor = new();
    private readonly Mock<ICircuitBreakerService> _circuitBreaker = new();

    private readonly AutomationRun _run;

    public ReplayRunControllerTests()
    {
        var automation = new AutomationBuilder().WithStatus(AutomationStatus.Published).WithWebhookTrigger().Build();
        _run = new AutomationRunBuilder().WithAutomationId(automation.Id).AsFailed().Build();

        _automationService
            .Setup(s => s.GetAutomationAsync(automation.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(automation);
        _runService
            .Setup(s => s.GetRunAsync(_run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_run);
        _authorizationService
            .Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), It.IsAny<string>()))
            .ReturnsAsync(AuthorizationResult.Success());
        _circuitBreaker
            .Setup(s => s.IsRunAllowedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    [Fact]
    public async Task ReplayRun_EngineNotRunning_Returns409()
    {
        _executor
            .Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>?>()))
            .ThrowsAsync(new AutomationEngineNotRunningException());

        var result = await Controller().ReplayRun(_run.Id);

        result.ShouldBeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task ReplayRun_WorkspaceMissing_Returns409()
    {
        var error = new AutomationWorkspaceNotFoundException(Guid.NewGuid(), "Order confirmation");
        _executor
            .Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>?>()))
            .ThrowsAsync(error);

        var result = await Controller().ReplayRun(_run.Id);

        result.ShouldBeOfType<ConflictObjectResult>()
            .Value.ShouldBeOfType<ProblemDetails>().Detail.ShouldBe(error.Message);
    }

    [Fact]
    public async Task ReplayRun_OverTheRateLimit_Returns409()
    {
        var error = new RateLimitExceededException(_run.AutomationId, "exceeded rate limit of 60 runs per minute");
        _executor
            .Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>?>()))
            .ThrowsAsync(error);

        var result = await Controller().ReplayRun(_run.Id);

        result.ShouldBeOfType<ConflictObjectResult>()
            .Value.ShouldBeOfType<ProblemDetails>().Detail.ShouldBe(error.Message);
    }

    [Fact]
    public async Task Replay_redispatches_stored_webhook_data_without_credential_headers()
    {
        var run = new AutomationRunBuilder()
            .WithAutomationId(_run.AutomationId)
            .AsFailed()
            .WithTriggerData("""
                {"method":"POST","body":"{\"token\":\"t\"}","headers":{"Cookie":"session=abc","authorization":"Bearer abc","PROXY-AUTHORIZATION":"Basic abc","X-Request-Id":"abc","X-Custom":"c"},"query":{"a":"1"}}
                """)
            .Build();
        _runService
            .Setup(s => s.GetRunAsync(run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        Dictionary<string, object?>? replayed = null;
        _executor
            .Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>?>()))
            .Callback<Automation, string, string?, Dictionary<string, object?>?, CancellationToken, IReadOnlyList<Guid>?>(
                (_, _, _, data, _, _) => replayed = data)
            .ReturnsAsync(Guid.NewGuid());

        var result = await Controller().ReplayRun(run.Id);

        result.ShouldBeOfType<AcceptedResult>();
        replayed.ShouldNotBeNull();
        var headers = replayed!["headers"].ShouldBeOfType<Dictionary<string, object?>>();
        headers.Keys.OrderBy(k => k).ShouldBe(["X-Custom", "X-Request-Id"]);
        replayed["body"].ShouldBe("""{"token":"t"}""");
        replayed["query"].ShouldBeOfType<Dictionary<string, object?>>()["a"].ShouldBe("1");
    }

    [Fact]
    public async Task Replay_of_stored_data_with_duplicate_keys_redispatches_without_credential_headers()
    {
        var run = new AutomationRunBuilder()
            .WithAutomationId(_run.AutomationId)
            .AsFailed()
            .WithTriggerData("""{"headers":{"Cookie":"a","cookie":"b","X-Custom":"c"},"method":"POST","method":"PUT"}""")
            .Build();
        _runService
            .Setup(s => s.GetRunAsync(run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        Dictionary<string, object?>? replayed = null;
        _executor
            .Setup(e => e.ExecuteAsync(
                It.IsAny<Automation>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object?>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyList<Guid>?>()))
            .Callback<Automation, string, string?, Dictionary<string, object?>?, CancellationToken, IReadOnlyList<Guid>?>(
                (_, _, _, data, _, _) => replayed = data)
            .ReturnsAsync(Guid.NewGuid());

        var result = await Controller().ReplayRun(run.Id);

        result.ShouldBeOfType<AcceptedResult>();
        replayed!["headers"].ShouldBeOfType<Dictionary<string, object?>>().Keys.ShouldBe(["X-Custom"]);
    }

    private ReplayRunController Controller()
        => new(_runService.Object, _automationService.Object, _authorizationService.Object, _executor.Object, _circuitBreaker.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
}

using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Umbraco.Automate.Core;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.OpenIddict.Credentials;
using Umbraco.Automate.Slack.Connection;

namespace Umbraco.Automate.Slack.Actions;

/// <summary>
/// Posts a message to a Slack channel using the Slack Web API.
/// Requires a Slack connection with the <c>chat:write</c> scope.
/// </summary>
[Action("slack.sendMessage", "Send Slack Message",
    Description = "Posts a message to a Slack channel.",
    Group = "Messaging",
    Icon = "icon-message",
    ConnectionTypeAlias = "slack")]
public sealed class SendMessageAction : ActionBase<SendMessageSettings, SendMessageOutput>
{
    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="SendMessageAction"/> class.
    /// </summary>
    /// <param name="infrastructure">The action infrastructure.</param>
    /// <param name="httpClientFactory">Creates the client that calls Slack.</param>
    /// <param name="credentialsService">
    /// Not used: the connection type resolves the access token. Kept so existing callers still compile.
    /// </param>
    public SendMessageAction(
        ActionInfrastructure infrastructure,
        IHttpClientFactory httpClientFactory,
        IOAuthCredentialsService credentialsService)
        : base(infrastructure)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <inheritdoc />
    public override async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<SendMessageSettings>();

        if (string.IsNullOrWhiteSpace(settings.Channel))
        {
            return ActionResult.Failed(
                new ArgumentException("Channel is required."),
                StepRunErrorCategory.Validation);
        }

        if (string.IsNullOrWhiteSpace(settings.Message))
        {
            return ActionResult.Failed(
                new ArgumentException("Message is required."),
                StepRunErrorCategory.Validation);
        }

        // The connection type sends the request, so it can renew an access token that Slack rejects.
        var connection = context.Connection
            ?? throw new InvalidOperationException("A Slack connection is required to send messages.");
        var connectionType = connection.ConnectionType as SlackConnectionType
            ?? throw new InvalidOperationException(
                $"Sending Slack messages requires the '{nameof(SlackConnectionType)}' connection type, " +
                $"but this connection uses '{connection.ConnectionType.GetType().Name}'.");

        var connectionSettings = connection.GetSettings<SlackConnectionSettings>();
        if (connectionSettings.OAuthCredentialsId is not { } credentialId || credentialId == Guid.Empty)
        {
            return ActionResult.Failed(
                new InvalidOperationException("Slack workspace is not authenticated."),
                StepRunErrorCategory.Authentication);
        }

        // Call the Slack chat.postMessage API.
        using var client = _httpClientFactory.CreateClient(Constants.HttpClients.Default);
        using var response = await connectionType.SendWithAccessTokenAsync(
            credentialId,
            client,
            () => new HttpRequestMessage(HttpMethod.Post, "https://slack.com/api/chat.postMessage")
            {
                Content = JsonContent.Create(new { channel = settings.Channel, text = settings.Message }),
            },
            cancellationToken);

        if (response is null)
        {
            return ActionResult.Failed(
                new InvalidOperationException("Slack access token is expired or revoked. Please re-authenticate."),
                StepRunErrorCategory.Authentication);
        }

        var result = await response.Content.ReadFromJsonAsync<SlackApiResponse>(cancellationToken);

        if (result?.Ok != true)
        {
            return ActionResult.Failed(
                new InvalidOperationException($"Slack API error: {result?.Error ?? "unknown"}"),
                StepRunErrorCategory.InvalidResponse);
        }

        return Success(new SendMessageOutput
        {
            Channel = result.Channel,
            Ts = result.Ts,
        });
    }

    private sealed class SlackApiResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }

        [JsonPropertyName("channel")]
        public string? Channel { get; set; }

        [JsonPropertyName("ts")]
        public string? Ts { get; set; }
    }
}

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Reflection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.OpenIddict.Controllers;
using Umbraco.Automate.OpenIddict.Credentials;
using Umbraco.Automate.OpenIddict.Credentials.Persistence;
using Umbraco.Automate.OpenIddict.Extensions;
using Umbraco.Automate.OpenIddict.Providers;
using Umbraco.Automate.Slack.Actions;
using Umbraco.Automate.Slack.Configuration;
using Umbraco.Automate.Slack.Connection;

namespace Umbraco.Automate.Slack.Tests.Integration;

/// <summary>
/// A real ASP.NET Core host on Kestrel carrying the OpenIddict client from the same registration
/// <c>AddAutomateOpenIddict</c> and <c>SlackComposer</c> use, the real OAuth challenge and callback
/// controllers, and the real credentials service and repository over a throwaway SQLite file. Only Slack's
/// HTTP endpoints are faked (see <see cref="FakeSlackHandler"/>).
/// </summary>
internal sealed class SlackOAuthTestHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _databasePath;
    private readonly DbContextOptions<OpenIddictDbContext> _dbOptions;

    private SlackOAuthTestHost(
        WebApplication app,
        string databasePath,
        DbContextOptions<OpenIddictDbContext> dbOptions,
        FakeSlackHandler slack,
        CapturingLoggerProvider log)
    {
        Log = log;
        _app = app;
        _databasePath = databasePath;
        _dbOptions = dbOptions;
        Slack = slack;
        BaseAddress = new Uri(app.Urls.First());
    }

    public FakeSlackHandler Slack { get; }

    /// <summary>Gets warnings and errors the host logged, to explain a failed request.</summary>
    public CapturingLoggerProvider Log { get; }

    public Uri BaseAddress { get; }

    public IServiceProvider Services => _app.Services;

    public OpenIddictDbContext CreateDbContext() => new(_dbOptions);

    /// <summary>Stores a Slack credential as a completed sign-in would, and returns its ID.</summary>
    public async Task<Guid> StoreCredentialAsync(
        string accessToken,
        string? refreshToken,
        DateTime? expiresUtc = null,
        string? userAccessToken = null)
    {
        var credentials = await Services.GetRequiredService<IOAuthCredentialsService>().CreateCredentialsAsync(new OAuthCredentials
        {
            Provider = "Slack",
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresUtc = expiresUtc,
            UserAccessToken = userAccessToken,
        });

        return credentials.Id;
    }

    /// <summary>Gets the stored credential, read back from the database.</summary>
    public async Task<OAuthCredentialsEntity> GetStoredCredentialAsync(Guid id)
    {
        await using var db = CreateDbContext();
        return await db.OAuthCredentials.SingleAsync(c => c.Id == id);
    }

    /// <summary>Runs the real Send Slack Message action against a connection holding the credential.</summary>
    public Task<ActionResult> SendMessageAsync(Guid credentialsId, CancellationToken cancellationToken = default)
    {
        var action = new SendMessageAction(
            new ActionInfrastructure(new UnusedModelResolver()),
            Services.GetRequiredService<IHttpClientFactory>(),
            Services.GetRequiredService<IOAuthCredentialsService>());

        return action.ExecuteAsync(
            new ActionContext
            {
                AutomationId = Guid.NewGuid(),
                RunId = Guid.NewGuid(),
                StepId = Guid.NewGuid(),
                ActionAlias = action.Alias,
                Settings = new SendMessageSettings { Channel = "C1", Message = "Hello" },
                Connection = new ConfiguredConnection(
                    new Core.Connections.Connection { Id = Guid.NewGuid(), Alias = "slack", Name = "Slack", Type = "slack" },
                    CreateConnectionType(),
                    new SlackConnectionSettings { OAuthCredentialsId = credentialsId }),
            },
            cancellationToken);
    }

    /// <summary>Runs the check behind the backoffice's <b>Test connection</b> button.</summary>
    public Task<ConnectionValidationResult> TestConnectionAsync(Guid credentialsId, CancellationToken cancellationToken = default)
        => CreateConnectionType().ValidateAsync(
            new SlackConnectionSettings { OAuthCredentialsId = credentialsId },
            cancellationToken);

    private SlackConnectionType CreateConnectionType() => new(
        new ConnectionTypeInfrastructure(new UnusedModelResolver()),
        Services.GetRequiredService<IOAuthCredentialsService>(),
        Services.GetRequiredService<IHttpClientFactory>());

    /// <param name="botScopes">Bot scopes (<c>Umbraco:Automate:Providers:Slack:Scopes</c>).</param>
    /// <param name="userScopes">User scopes (<c>Umbraco:Automate:Providers:Slack:UserScopes</c>).</param>
    public static async Task<SlackOAuthTestHost> StartAsync(string[] botScopes, string[] userScopes)
    {
        // A file, so every context gets its own connection as on a site: tests run steps in parallel, and one
        // shared in-memory connection can't be used from two threads. Pooling=False releases the file on close.
        var databasePath = Path.Combine(Path.GetTempPath(), $"slack_oauth_{Guid.NewGuid():N}.sqlite");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        var dbOptions = new DbContextOptionsBuilder<OpenIddictDbContext>().UseSqlite(connectionString).Options;
        await using (var context = new OpenIddictDbContext(dbOptions))
        {
            await context.Database.EnsureCreatedAsync();
        }

        var slack = new FakeSlackHandler();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(SlackOAuthTestHost).Assembly.GetName().Name,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var log = new CapturingLoggerProvider();
        builder.Logging.AddProvider(log);

        var configuration = new Dictionary<string, string?>
        {
            ["Umbraco:Automate:Providers:Slack:ClientId"] = "test-client-id",
            ["Umbraco:Automate:Providers:Slack:ClientSecret"] = "test-client-secret",
        };
        for (var i = 0; i < botScopes.Length; i++)
        {
            configuration[$"Umbraco:Automate:Providers:Slack:Scopes:{i}"] = botScopes[i];
        }

        for (var i = 0; i < userScopes.Length; i++)
        {
            configuration[$"Umbraco:Automate:Providers:Slack:UserScopes:{i}"] = userScopes[i];
        }

        builder.Configuration.AddInMemoryCollection(configuration);

        var services = builder.Services;
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        services.AddSingleton(TimeProvider.System);

        // The services AddAutomateOpenIddict registers that the OAuth controllers need, with the field
        // protector and database swapped for test doubles. The rest of it needs an Umbraco site.
        services.AddSingleton<ISensitiveFieldProtector, PassthroughFieldProtector>();
        services.AddSingleton<IDbContextFactory<OpenIddictDbContext>>(new TestDbContextFactory(dbOptions));
        services.AddSingleton<OAuthCredentialsFactory>();
        services.AddSingleton<IOAuthCredentialsRepository, EFCoreOAuthCredentialsRepository>();
        services.AddSingleton<IOAuthProviderConfigurationSource, ConfigurationOAuthProviderConfigurationSource>();
        services.AddSingleton<IOAuthCredentialsService, OAuthCredentialsService>();

        // The OpenIddict client exactly as AddAutomateOpenIddict and SlackComposer register it on a site.
        services.AddAutomateOpenIddictClient();
        SlackComposer.AddSlackOpenIddictClient(services);

        // Test-only settings on top of the production registration.
        services.AddOpenIddict()
            .AddClient(options =>
            {
                // On a site, Umbraco CMS registers OpenIddict's core services and token store. This host
                // has neither, and nothing under test reads the stored token entries.
                options.DisableTokenStorage();

                // The host listens on plain http, and OpenIddict otherwise rejects challenge and callback
                // requests that did not arrive over https.
                options.UseAspNetCore().DisableTransportSecurityRequirement();
            });

        // Send OpenIddict's outbound calls (discovery, token endpoint) to the fake instead of slack.com.
        // OpenIddict names its HTTP clients per provider and replaces their primary handler in its own
        // post-configuration, so a handler wrapped around every named client is the reliable hook.
        var fakeInvoker = new HttpMessageInvoker(slack, disposeHandler: false);
        services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(handlerBuilder =>
                handlerBuilder.AdditionalHandlers.Add(new ShortCircuitToFake(fakeInvoker))));

        // Only the two OAuth controllers; the rest of the assembly needs Umbraco.
        services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Add(new AssemblyPart(typeof(OAuthCallbackController).Assembly));
                manager.FeatureProviders.Add(new OnlyOAuthControllers());
            });

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.MapControllers();
        await app.StartAsync();

        return new SlackOAuthTestHost(app, databasePath, dbOptions, slack, log);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        File.Delete(_databasePath);
    }

    private sealed class ShortCircuitToFake(HttpMessageInvoker fake) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fake.SendAsync(request, cancellationToken);
    }

    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

        public string Text => string.Join(Environment.NewLine, _entries);

        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class Capture(string category, System.Collections.Concurrent.ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
                }
            }
        }
    }

    private sealed class OnlyOAuthControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            var allowed = new[] { typeof(OAuthCallbackController).GetTypeInfo(), typeof(OAuthChallengeController).GetTypeInfo() };
            foreach (var type in feature.Controllers.ToList())
            {
                if (!allowed.Contains(type))
                {
                    feature.Controllers.Remove(type);
                }
            }
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<OpenIddictDbContext> options)
        : IDbContextFactory<OpenIddictDbContext>
    {
        public OpenIddictDbContext CreateDbContext() => new(options);
    }

    /// <summary>The tests hand settings over already resolved, so nothing should ask for this.</summary>
    private sealed class UnusedModelResolver : IEditableModelResolver
    {
        public TModel? ResolveModel<TModel>(string modelId, object? data, EditableModelSchema? schema = null)
            where TModel : class, new()
            => throw new NotSupportedException();

        public object? ResolveModel(string modelId, Type modelType, object? data, EditableModelSchema? schema = null)
            => throw new NotSupportedException();
    }

    private sealed class PassthroughFieldProtector : ISensitiveFieldProtector
    {
        public string? Protect(string? value) => value;
        public string? Unprotect(string? value) => value;
        public bool IsProtected(string? value) => false;
    }
}

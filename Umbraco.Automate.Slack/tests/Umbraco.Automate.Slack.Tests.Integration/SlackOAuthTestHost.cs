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
using Microsoft.Extensions.Options;
using OpenIddict.Client;
using System.Reflection;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.OpenIddict.Controllers;
using Umbraco.Automate.OpenIddict.Credentials;
using Umbraco.Automate.OpenIddict.Credentials.Persistence;
using Umbraco.Automate.OpenIddict.Providers;
using Umbraco.Automate.Slack.Configuration;

namespace Umbraco.Automate.Slack.Tests.Integration;

/// <summary>
/// A real ASP.NET Core host on Kestrel carrying the OpenIddict client wired as
/// <c>AddAutomateOpenIddict</c> and <c>SlackComposer</c> wire it, the real OAuth challenge and callback
/// controllers, and the real credentials service and repository over in-memory SQLite. Only Slack's HTTP
/// endpoints are faked (see <see cref="FakeSlackHandler"/>).
/// </summary>
internal sealed class SlackOAuthTestHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<OpenIddictDbContext> _dbOptions;

    private SlackOAuthTestHost(
        WebApplication app,
        SqliteConnection connection,
        DbContextOptions<OpenIddictDbContext> dbOptions,
        FakeSlackHandler slack,
        CapturingLoggerProvider log)
    {
        Log = log;
        _app = app;
        _connection = connection;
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

    /// <param name="botScopes">Bot scopes (<c>Umbraco:Automate:Providers:Slack:Scopes</c>).</param>
    /// <param name="userScopes">User scopes (<c>Umbraco:Automate:Providers:Slack:UserScopes</c>).</param>
    public static async Task<SlackOAuthTestHost> StartAsync(string[] botScopes, string[] userScopes)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var dbOptions = new DbContextOptionsBuilder<OpenIddictDbContext>().UseSqlite(connection).Options;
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

        // What AddAutomateOpenIddict registers.
        services.AddSingleton<ISensitiveFieldProtector, PassthroughFieldProtector>();
        services.AddSingleton<IDbContextFactory<OpenIddictDbContext>>(new SharedConnectionDbContextFactory(dbOptions));
        services.AddSingleton<OAuthCredentialsFactory>();
        services.AddSingleton<IOAuthCredentialsRepository, EFCoreOAuthCredentialsRepository>();
        services.AddSingleton<IOAuthProviderConfigurationSource, ConfigurationOAuthProviderConfigurationSource>();
        services.AddSingleton<IOAuthCredentialsService, OAuthCredentialsService>();
        services.AddSingleton<IPostConfigureOptions<OpenIddictClientOptions>, OpenIddictClientCredentialsConfigurator>();
        services.AddOpenIddict()
            .AddClient(options =>
            {
                options.AllowAuthorizationCodeFlow();
                options.AllowRefreshTokenFlow();

                // Test-only: on a site, Umbraco CMS registers OpenIddict's core services and token store.
                // This host has neither, and nothing under test reads the stored token entries.
                options.DisableTokenStorage();
                options.SetRedirectionEndpointUris("umbraco/automate/oauth/callback");
                options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
                options.UseAspNetCore()
                    .EnableRedirectionEndpointPassthrough()
                    // Test-only: the host listens on plain http, and OpenIddict otherwise rejects
                    // challenge and callback requests that did not arrive over https.
                    .DisableTransportSecurityRequirement();
                options.UseWebProviders();
            });

        // What SlackComposer registers.
        services.AddSingleton<ISlackScopeConfiguration, ConfigurationSlackScopeConfiguration>();
        services.AddOpenIddict()
            .AddClient(options =>
            {
                options.UseWebProviders().AddSlack(_ => { });
                foreach (var descriptor in SlackOAuthHandlers.Descriptors)
                {
                    options.AddEventHandler(descriptor);
                }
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

        return new SlackOAuthTestHost(app, connection, dbOptions, slack, log);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _connection.Dispose();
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

    private sealed class SharedConnectionDbContextFactory(DbContextOptions<OpenIddictDbContext> options)
        : IDbContextFactory<OpenIddictDbContext>
    {
        public OpenIddictDbContext CreateDbContext() => new(options);
    }

    private sealed class PassthroughFieldProtector : ISensitiveFieldProtector
    {
        public string? Protect(string? value) => value;
        public string? Unprotect(string? value) => value;
        public bool IsProtected(string? value) => false;
    }
}

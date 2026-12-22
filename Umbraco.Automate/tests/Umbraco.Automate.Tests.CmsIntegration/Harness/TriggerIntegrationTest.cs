using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Dispatch;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Migrations;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Extensions;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Tests.Common.Testing;
using Umbraco.Cms.Tests.Integration.Testing;
using Umbraco.Extensions;

namespace Umbraco.Automate.Tests.CmsIntegration.Harness;

/// <summary>
/// A booted CMS with Automate's notification triggers wired up, recording what they dispatch.
/// </summary>
[UmbracoTest(Database = UmbracoTestOptions.Database.NewSchemaPerTest)]
public abstract class TriggerIntegrationTest : UmbracoIntegrationTest
{
    private protected RecordingTriggerDispatcher Dispatcher
        => (RecordingTriggerDispatcher)GetRequiredService<ITriggerDispatcher>();

    protected override void CustomTestSetup(IUmbracoBuilder builder)
    {
        // No composers run here, so register just what the trigger path takes.
        builder.Services.AddSingleton<IConfigurationReferenceResolver, ConfigurationReferenceResolver>();
        builder.Services.AddSingleton<IEditableModelResolver, EditableModelResolver>();
        builder.Services.AddSingleton<TriggerInfrastructure>();
        builder.Services.AddSingleton<IAutomationOriginAccessor, AutomationOriginAccessor>();
        builder.RegisterTriggerNotificationHandlers();

        builder.Services.AddUnique<ITriggerSubscriptionRegistry, AllSubscribedTriggerRegistry>();
        builder.Services.AddUnique<ITriggerDispatcher, RecordingTriggerDispatcher>();

        // Left pending, Automate's package migration holds the runtime at Upgrading, where nothing is dispatched.
        // With it removed, no package migration runs in the background, so these tests need no start-up wait. Don't copy
        // PublishContentSharedPropertiesTests' readiness wait here: with IRuntime mocked (Boot is off), readiness is never set.
        builder.PackageMigrationPlans().Remove<UmbracoAutomateMigrationPlan>();
    }
}

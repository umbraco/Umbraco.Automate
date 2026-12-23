using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Configuration;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Automations;
using Umbraco.Automate.Core.Bindings;
using Umbraco.Automate.Core.Conditions;
using Umbraco.Automate.Core.Connections;
using Umbraco.Automate.Core.ControlFlow;
using Umbraco.Automate.Core.ControlFlow.BuiltIn;
using Umbraco.Automate.Core.Diagnostics;
using Umbraco.Automate.Core.Execution.ControlFlow;
using Umbraco.Automate.Core.Runs;
using Umbraco.Automate.Core.StepTypes;
using Umbraco.Cms.Core.Events;
using WorkflowCore.Models;

namespace Umbraco.Automate.Core.Execution;

/// <summary>
/// Default <see cref="IWorkflowCompiler"/> that compiles an automation definition
/// into a WorkflowCore workflow definition by resolving step aliases against both
/// the action and control flow collections.
/// </summary>
internal sealed class WorkflowCompiler : IWorkflowCompiler
{
    private readonly ActionCollection _actions;
    private readonly ControlFlowCollection _controlFlows;
    private readonly ActionMiddlewarePipeline _pipeline;
    private readonly BindingEvaluator _bindingEvaluator;
    private readonly ForEachCollectionCache _collectionCache;
    private readonly StepOutputHydrationCache _hydrationCache;
    private readonly SettingsBindingResolver _settingsBindingResolver;
    private readonly ConditionEvaluator _conditionEvaluator;
    private readonly IAutomationRunRepository _runRepository;
    private readonly IConnectionService _connectionService;
    private readonly IStepErrorClassifier _errorClassifier;
    private readonly AutomateMetrics _metrics;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<WorkflowCompiler> _logger;

    public WorkflowCompiler(
        ActionCollection actions,
        ControlFlowCollection controlFlows,
        ActionMiddlewarePipeline pipeline,
        BindingEvaluator bindingEvaluator,
        ForEachCollectionCache collectionCache,
        StepOutputHydrationCache hydrationCache,
        SettingsBindingResolver settingsBindingResolver,
        ConditionEvaluator conditionEvaluator,
        IAutomationRunRepository runRepository,
        IConnectionService connectionService,
        IStepErrorClassifier errorClassifier,
        AutomateMetrics metrics,
        IServiceProvider serviceProvider,
        ILogger<WorkflowCompiler> logger)
    {
        _actions = actions;
        _controlFlows = controlFlows;
        _pipeline = pipeline;
        _bindingEvaluator = bindingEvaluator;
        _collectionCache = collectionCache;
        _hydrationCache = hydrationCache;
        _settingsBindingResolver = settingsBindingResolver;
        _conditionEvaluator = conditionEvaluator;
        _runRepository = runRepository;
        _connectionService = connectionService;
        _errorClassifier = errorClassifier;
        _metrics = metrics;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public WorkflowDefinition Compile(Automation automation, string workflowId)
    {
        var definition = new WorkflowDefinition
        {
            Id = workflowId,
            Version = automation.Version,
            DataType = typeof(AutomationWorkflowData),
        };

        // Identify which steps are container control flow types (ForEach, While, Parallel).
        var containerStepIds = IdentifyContainerSteps(automation.Steps);

        // Run graph analysis to determine children and convergence for containers.
        var containerScopes = GraphAnalyzer.Analyze(automation.Connections, containerStepIds, _logger);

        // How a failing connection filter names the step its connection goes to.
        var targets = new Dictionary<Guid, string>();
        foreach (var step in automation.Steps)
        {
            targets[step.Id] = DescribeTarget(step, step.Id);
        }

        // Build the per-container outgoing edge list (target + optional filter). Containers
        // need this at runtime to evaluate filters in iteration context — the filter cannot
        // ride on a WorkflowCore outcome because outcome lambdas have no access to loop.*.
        var containerBranchEdges = BuildContainerBranchEdges(automation.Connections, containerStepIds, targets);

        // Sort steps by connections to determine execution order.
        var orderedSteps = TopologicalSort(automation.Steps, automation.Connections);
        var stepIndex = 0;
        var stepIdToIndex = new Dictionary<Guid, int>();

        foreach (var stepConfig in orderedSteps)
        {
            var edges = containerBranchEdges.TryGetValue(stepConfig.Id, out var e)
                ? e
                : Array.Empty<ContainerBranchEdge>();

            var workflowStep = CompileStep(stepConfig, edges);
            var currentIndex = stepIndex++;
            stepIdToIndex[stepConfig.Id] = currentIndex;

            workflowStep.Id = currentIndex;
            workflowStep.Name = stepConfig.Name;

            definition.Steps.Add(workflowStep);
        }

        // Wire up step transitions (outcomes).
        // Container steps are excluded — their child relationships are handled via Children + Branch().
        // Filters on their body edges are honoured by the container body itself (see the
        // ContainerBranchEdge plumbing above), and the done edge's filter by WireContainerChildren.
        var filterEvaluator = new ConnectionFilterEvaluator(_conditionEvaluator, _collectionCache, _hydrationCache);
        WireTransitions(definition, automation.Connections, stepIdToIndex, containerStepIds, filterEvaluator, targets);

        // Wire up container children and convergence outcomes — must happen after all steps are indexed.
        WireContainerChildren(definition, containerScopes, stepIdToIndex, filterEvaluator, targets);

        return definition;
    }

    /// <summary>
    /// Indexes the body connections leaving each container step. Each entry pairs the target
    /// step ID with the connection's filter (if any) so the container's runtime body can
    /// evaluate the filter with iteration context.
    /// </summary>
    /// <remarks>
    /// Done edges are excluded. The step on a container's done handle runs after the container
    /// finishes, wired (with the edge's filter) as the container's outcome by
    /// <see cref="WireContainerChildren"/>; treating it as a branch edge here would spawn it once
    /// per iteration as well.
    /// </remarks>
    internal static Dictionary<Guid, IReadOnlyList<ContainerBranchEdge>> BuildContainerBranchEdges(
        IList<StepConnection> connections,
        IReadOnlySet<Guid> containerStepIds,
        IReadOnlyDictionary<Guid, string> targets)
    {
        var result = new Dictionary<Guid, List<ContainerBranchEdge>>();

        foreach (var connection in connections)
        {
            if (!containerStepIds.Contains(connection.SourceStepId))
            {
                continue;
            }

            if (ContainerHandles.IsDone(connection.SourceHandle))
            {
                continue;
            }

            if (!result.TryGetValue(connection.SourceStepId, out var list))
            {
                list = [];
                result[connection.SourceStepId] = list;
            }

            // A connection to a step that isn't there still compiles.
            var target = targets.GetValueOrDefault(connection.TargetStepId) ?? DescribeTarget(null, connection.TargetStepId);
            list.Add(new ContainerBranchEdge(connection.TargetStepId, connection.Filter, target));
        }

        return result.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ContainerBranchEdge>)kv.Value);
    }

    /// <summary>
    /// How the error of a connection's filter names the step the connection goes to. Step names can
    /// repeat but aliases can't, so both are given. A step that isn't there only has its ID.
    /// </summary>
    internal static string DescribeTarget(StepConfiguration? step, Guid stepId)
        => step is null ? $"'{stepId}'"
            : string.IsNullOrEmpty(step.Alias) ? $"'{step.Name}'"
            : $"'{step.Name}' ({step.Alias})";

    private HashSet<Guid> IdentifyContainerSteps(IList<StepConfiguration> steps)
    {
        var containerIds = new HashSet<Guid>();

        foreach (var step in steps)
        {
            var controlFlow = _controlFlows.GetByAlias(step.ActionAlias);
            if (controlFlow is ForEachControlFlow or WhileControlFlow or ParallelControlFlow)
            {
                containerIds.Add(step.Id);
            }
        }

        return containerIds;
    }

    private WorkflowStep CompileStep(StepConfiguration stepConfig, IReadOnlyList<ContainerBranchEdge> branchEdges)
    {
        // Try action collection first.
        var action = _actions.GetByAlias(stepConfig.ActionAlias);
        if (action is not null)
        {
            var stepBody = new ActionStepBody(
                stepConfig,
                action,
                _pipeline,
                _bindingEvaluator,
                _collectionCache,
                _hydrationCache,
                _settingsBindingResolver,
                _runRepository,
                _connectionService,
                _errorClassifier,
                _serviceProvider.GetRequiredService<IOptions<ExecutionOptions>>(),
                _metrics,
                _serviceProvider.GetRequiredService<IEventAggregator>(),
                _serviceProvider.GetRequiredService<ILogger<ActionStepBody>>());

            var workflowStep = new ActionWorkflowStep(stepConfig, stepBody);
            ApplyErrorBehavior(workflowStep, stepConfig, _serviceProvider.GetRequiredService<IOptions<ExecutionOptions>>().Value);
            return workflowStep;
        }

        // Try control flow collection.
        var controlFlow = _controlFlows.GetByAlias(stepConfig.ActionAlias);
        if (controlFlow is not null)
        {
            return CompileControlFlowStep(stepConfig, controlFlow, branchEdges);
        }

        _logger.LogWarning("Step type '{ActionAlias}' not found in action or control flow collections; step {StepId} cannot run on this server",
            stepConfig.ActionAlias, stepConfig.Id);
        return CompileUnavailableStep(stepConfig);
    }

    /// <summary>
    /// Compiles a step that can't be resolved into one that fails when it runs. Leaving it out would
    /// let the run carry on without it, with later steps binding to its missing output.
    /// </summary>
    private WorkflowStep CompileUnavailableStep(StepConfiguration stepConfig)
    {
        var workflowStep = new ControlFlowWorkflowStep(stepConfig, new UnavailableStepBody(stepConfig, _runRepository, _metrics, _logger));
        ApplyErrorBehavior(workflowStep, stepConfig, _serviceProvider.GetRequiredService<IOptions<ExecutionOptions>>().Value);
        return workflowStep;
    }

    private WorkflowStep CompileControlFlowStep(
        StepConfiguration stepConfig,
        IControlFlow controlFlow,
        IReadOnlyList<ContainerBranchEdge> branchEdges)
    {
        switch (controlFlow)
        {
            case IfControlFlow:
            {
                var settings = ResolveSettings<IfControlFlowSettings>(stepConfig, controlFlow) ?? new IfControlFlowSettings();
                return new ControlFlowWorkflowStep(stepConfig, new IfStepBody(stepConfig, settings, _conditionEvaluator, _collectionCache, _hydrationCache, _runRepository));
            }

            case SwitchControlFlow:
            {
                var settings = ResolveSettings<SwitchControlFlowSettings>(stepConfig, controlFlow) ?? new SwitchControlFlowSettings();
                return new ControlFlowWorkflowStep(stepConfig, new SwitchStepBody(stepConfig, settings, _conditionEvaluator, _collectionCache, _hydrationCache, _runRepository));
            }

            case ForEachControlFlow:
            {
                var settings = ResolveSettings<ForEachControlFlowSettings>(stepConfig, controlFlow) ?? new ForEachControlFlowSettings();
                return new ControlFlowWorkflowStep(stepConfig, new ForEachContainerStepBody(
                    stepConfig, settings, _collectionCache, _hydrationCache, _conditionEvaluator, _runRepository, branchEdges));
            }

            case WhileControlFlow:
            {
                var settings = ResolveSettings<WhileControlFlowSettings>(stepConfig, controlFlow) ?? new WhileControlFlowSettings();
                return new ControlFlowWorkflowStep(stepConfig, new WhileContainerStepBody(
                    stepConfig, settings, _collectionCache, _hydrationCache, _conditionEvaluator, _runRepository, branchEdges));
            }

            case ParallelControlFlow:
            {
                return new ControlFlowWorkflowStep(stepConfig, new ParallelContainerStepBody(stepConfig, _collectionCache, _hydrationCache, _conditionEvaluator, branchEdges));
            }

            default:
                _logger.LogWarning("Control flow type '{Alias}' does not have a compiled step body; step {StepId} cannot run on this server",
                    controlFlow.Alias, stepConfig.Id);
                return CompileUnavailableStep(stepConfig);
        }
    }

    private static TSettings? ResolveSettings<TSettings>(StepConfiguration stepConfig, IControlFlow controlFlow)
        where TSettings : class
    {
        if (stepConfig.Settings.Count == 0)
        {
            return null;
        }

        return controlFlow.ResolveSettings(stepConfig.Settings) as TSettings;
    }

    /// <summary>
    /// Applies the step's configured error behavior to the WorkflowCore <see cref="WorkflowStep"/>.
    /// Without this, WorkflowCore falls back to the workflow's <c>DefaultErrorBehavior</c> (Retry)
    /// and retries every throwing step indefinitely — including ones where retry cannot help.
    /// Our <see cref="StepErrorBehavior"/> values intentionally mirror WorkflowCore's
    /// <see cref="WorkflowErrorHandling"/> so the cast is safe. The retry interval falls back
    /// to <see cref="ExecutionOptions.DefaultRetryInterval"/> when not set per-step, overriding
    /// WorkflowCore's built-in 60-second default.
    /// </summary>
    private static void ApplyErrorBehavior(WorkflowStep workflowStep, StepConfiguration stepConfig, ExecutionOptions executionOptions)
    {
        workflowStep.ErrorBehavior = (WorkflowErrorHandling)stepConfig.ErrorBehavior;
        workflowStep.RetryInterval = stepConfig.RetryInterval ?? executionOptions.DefaultRetryInterval;
    }

    private static void WireTransitions(
        WorkflowDefinition definition,
        IList<StepConnection> connections,
        Dictionary<Guid, int> stepIdToIndex,
        IReadOnlySet<Guid> containerStepIds,
        ConnectionFilterEvaluator filterEvaluator,
        IReadOnlyDictionary<Guid, string> targets)
    {
        if (connections.Count == 0)
        {
            // Sequential fallback: each step goes to the next.
            for (var i = 0; i < definition.Steps.Count - 1; i++)
            {
                definition.Steps.FindById(i).Outcomes.Add(new ValueOutcome { NextStep = i + 1 });
            }

            return;
        }

        // Connection-aware wiring: use outcome values from connections. Skip connections
        // originating from container steps — their transitions are handled by
        // WireContainerChildren via Children + Branch().
        var wired = connections
            .Where(c => !containerStepIds.Contains(c.SourceStepId)
                && stepIdToIndex.ContainsKey(c.SourceStepId)
                && stepIdToIndex.ContainsKey(c.TargetStepId))
            .ToList();

        // A step with any filtered connection evaluates all of its connections' filters itself
        // (see FilteredOutcomeStepBody), because only the step's execution context carries the
        // loop iteration that loop.* and the iteration's step outputs need. All of its
        // connections then use FilteredConnectionOutcome, so a plain ValueOutcome carrying a
        // branch value never meets a wrapped outcome value.
        var filteringSources = wired
            .Where(c => c.Filter is not null)
            .Select(c => c.SourceStepId)
            .ToHashSet();

        foreach (var connection in wired)
        {
            var sourceStep = definition.Steps.FindById(stepIdToIndex[connection.SourceStepId]);
            var targetIndex = stepIdToIndex[connection.TargetStepId];

            if (filteringSources.Contains(connection.SourceStepId))
            {
                if (sourceStep is not ConnectionFilteringWorkflowStep)
                {
                    throw new InvalidOperationException(
                        $"Step {connection.SourceStepId} has a filtered connection but cannot evaluate it.");
                }

                sourceStep.Outcomes.Add(new FilteredConnectionOutcome(
                    targetIndex, connection.Outcome, connection.Filter, filterEvaluator, targets[connection.TargetStepId]));
                continue;
            }

            var outcome = new ValueOutcome { NextStep = targetIndex };
            var outcomeValue = connection.Outcome;

            // No outcome means a plain default edge: Value stays null and matches any outcome.
            if (outcomeValue is not null)
            {
                Expression<Func<AutomationWorkflowData, object>> expr = _ => outcomeValue;
                outcome.Value = expr;
            }

            sourceStep.Outcomes.Add(outcome);
        }
    }

    /// <summary>
    /// Populates <see cref="WorkflowStep.Children"/> for container control flow steps using
    /// the graph analysis results. Only the container's <em>direct successors</em> (branch
    /// entry points) are added. Further siblings inside the body are reached via outcome
    /// routing, like a normal flow — which is critical because WorkflowCore's
    /// <c>ExecutionResultProcessor</c> spawns one <em>immediately-active</em> child pointer
    /// per <c>(branch value, child step ID)</c> pair when a container branches. If we added
    /// every transitive body step to <c>Children</c>, every body step would execute in
    /// parallel per iteration, bypassing all in-body outcome routing (e.g. an If step's
    /// <c>true</c>/<c>false</c> outcomes would be ignored).
    /// </summary>
    private static void WireContainerChildren(
        WorkflowDefinition definition,
        Dictionary<Guid, ContainerScope> containerScopes,
        Dictionary<Guid, int> stepIdToIndex,
        ConnectionFilterEvaluator filterEvaluator,
        IReadOnlyDictionary<Guid, string> targets)
    {
        foreach (var (containerStepId, scope) in containerScopes)
        {
            if (!stepIdToIndex.TryGetValue(containerStepId, out var containerIndex))
            {
                continue;
            }

            var containerStep = definition.Steps.FindById(containerIndex);

            // Add only the direct branch-entry step indices. WorkflowCore's
            // BuildNextPointer carries ContextItem and Scope through outcome chains, so
            // iteration context propagates to deeper body steps without enrolling them
            // here.
            foreach (var entryStepId in scope.BranchEntryStepIds)
            {
                if (stepIdToIndex.TryGetValue(entryStepId, out var childIndex))
                {
                    containerStep.Children.Add(childIndex);
                }
            }

            // Wire convergence: container's outcome points to the convergence step.
            if (!scope.ConvergenceStepId.HasValue ||
                !stepIdToIndex.TryGetValue(scope.ConvergenceStepId.Value, out var convergenceIndex))
            {
                continue;
            }

            // Route to the convergence step after all branches complete. Null value = matches any
            // outcome (default routing after Branch completes).
            if (scope.DoneFilter is null)
            {
                containerStep.Outcomes.Add(new ValueOutcome { NextStep = convergenceIndex });
                continue;
            }

            // The filter is evaluated when the container proceeds, which is once, after its body.
            if (containerStep is not ConnectionFilteringWorkflowStep)
            {
                throw new InvalidOperationException(
                    $"Step {containerStepId} has a filtered connection but cannot evaluate it.");
            }

            containerStep.Outcomes.Add(new FilteredConnectionOutcome(
                convergenceIndex, null, scope.DoneFilter, filterEvaluator, targets[scope.ConvergenceStepId.Value]));
        }
    }

    /// <summary>
    /// Orders steps by their connections using topological sort, excluding steps
    /// that are not reachable from the trigger. The trigger is represented by
    /// <see cref="Guid.Empty"/> as the <see cref="StepConnection.SourceStepId"/>.
    /// Falls back to original order if no connections exist.
    /// </summary>
    internal static List<StepConfiguration> TopologicalSort(
        IList<StepConfiguration> steps,
        IList<StepConnection> connections)
    {
        if (connections.Count == 0)
        {
            return [..steps];
        }

        // Build full adjacency graph including the trigger (Guid.Empty) so we can
        // determine which steps are reachable from the trigger.
        var fullAdjacency = new Dictionary<Guid, List<Guid>>();
        foreach (var step in steps)
        {
            fullAdjacency[step.Id] = [];
        }

        fullAdjacency[Guid.Empty] = [];

        foreach (var conn in connections)
        {
            if (fullAdjacency.ContainsKey(conn.SourceStepId) && fullAdjacency.ContainsKey(conn.TargetStepId))
            {
                fullAdjacency[conn.SourceStepId].Add(conn.TargetStepId);
            }
        }

        // BFS from the trigger to find reachable steps.
        var reachable = new HashSet<Guid>();
        var bfsQueue = new Queue<Guid>();
        bfsQueue.Enqueue(Guid.Empty);

        while (bfsQueue.Count > 0)
        {
            var id = bfsQueue.Dequeue();
            foreach (var neighbor in fullAdjacency[id])
            {
                if (reachable.Add(neighbor))
                {
                    bfsQueue.Enqueue(neighbor);
                }
            }
        }

        // Build adjacency and in-degree for reachable steps only.
        var adjacency = new Dictionary<Guid, List<Guid>>();
        var inDegree = new Dictionary<Guid, int>();

        foreach (var step in steps)
        {
            if (!reachable.Contains(step.Id))
            {
                continue;
            }

            adjacency[step.Id] = [];
            inDegree[step.Id] = 0;
        }

        foreach (var conn in connections)
        {
            if (adjacency.ContainsKey(conn.SourceStepId) && inDegree.ContainsKey(conn.TargetStepId))
            {
                adjacency[conn.SourceStepId].Add(conn.TargetStepId);
                inDegree[conn.TargetStepId]++;
            }
        }

        var queue = new Queue<Guid>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        var result = new List<StepConfiguration>();
        var stepLookup = steps.ToDictionary(s => s.Id);

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (stepLookup.TryGetValue(id, out var step))
            {
                result.Add(step);
            }

            foreach (var neighbor in adjacency[id])
            {
                inDegree[neighbor]--;
                if (inDegree[neighbor] == 0)
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        // If topological sort didn't include all reachable steps (cycle), fall back
        // to reachable steps in their original order.
        if (result.Count < adjacency.Count)
        {
            return steps.Where(s => reachable.Contains(s.Id)).ToList();
        }

        return result;
    }
}

using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;

/// <summary><c>msagent agent deploy</c> for a standalone workflow.</summary>
public sealed class WorkflowDeployService
{
    private readonly WorkflowProjectResolver _resolver;
    private readonly IManagedAgentRegistry _agents;
    private readonly IAgentDeploymentRegistry _deployments;
    private readonly IWorkflowStorePort _workflows;
    private readonly IWorkflowValidationPort _validation;
    private readonly WorkflowActivationPass _activation;
    private readonly WorkflowStateCache _workflowStates;
    private readonly ManagedAgentPrincipalResolver _principals;
    private readonly IClock _clock;

    /// <summary>Creates the service.</summary>
    /// <param name="resolver">Resolves the record, files and environment the deploy targets.</param>
    /// <param name="agents">The managed-agent table.</param>
    /// <param name="deployments">The deployment table.</param>
    /// <param name="workflows">Uploads the workflow.</param>
    /// <param name="validation">Requires a valid definition before any deployment writes.</param>
    /// <param name="activation">Binds connections and activates what is eligible.</param>
    /// <param name="workflowStates">Holds what the environment last reported about each workflow.</param>
    /// <param name="principals">Resolves the signed-in operator recorded as the deployer.</param>
    /// <param name="clock">Timestamps the deploy.</param>
    public WorkflowDeployService(WorkflowProjectResolver resolver, IManagedAgentRegistry agents, IAgentDeploymentRegistry deployments, IWorkflowStorePort workflows, IWorkflowValidationPort validation, WorkflowActivationPass activation, WorkflowStateCache workflowStates, ManagedAgentPrincipalResolver principals, IClock clock)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _agents = agents ?? throw new ArgumentNullException(nameof(agents));
        _deployments = deployments ?? throw new ArgumentNullException(nameof(deployments));
        _workflows = workflows ?? throw new ArgumentNullException(nameof(workflows));
        _validation = validation ?? throw new ArgumentNullException(nameof(validation));
        _activation = activation ?? throw new ArgumentNullException(nameof(activation));
        _workflowStates = workflowStates ?? throw new ArgumentNullException(nameof(workflowStates));
        _principals = principals ?? throw new ArgumentNullException(nameof(principals));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Uploads the local workflow to a deployment slot.</summary>
    /// <param name="request">The command input.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the deploy did.</returns>
    public async Task<ManagedAgentDeployResult> DeployAsync(ManagedAgentDeployRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        _resolver.ObserveDeployment(new()
        {
            PublishRequested = request.Publish,
            PublishStatus = request.Publish ? DeploymentPublishStatus.NotReached : DeploymentPublishStatus.NotRequested,
        });

        if (!string.IsNullOrWhiteSpace(request.SchemaName))
        {
            throw new UsageException("--schema-name does not apply to a workflow, which is addressed by its workflow id. Remove --schema-name.");
        }

        if (request.Retarget)
        {
            throw new UsageException("--retarget applies to an MCS agent, whose workspace connects to one environment. A workflow folder is deployed to each deployment's environment without connecting to it. Remove --retarget.");
        }

        var (target, deployment, environment) = await _resolver.ResolveDeploymentAsync(request.Project, request.AgentId, request.AgentName, request.DeploymentId, request.DeploymentName, "msagent agent deploy", cancellationToken, requireExplicitDeployment: true).ConfigureAwait(false);
        var stage = deployment.RequireStage();
        _resolver.ObserveDeployment(new() { DeploymentType = stage });
        environment = await _principals.BindActorAsync(environment, cancellationToken).ConfigureAwait(false);
        var deployedBy = await _principals.ResolveActorAsync(environment, cancellationToken).ConfigureAwait(false);

        if (!request.Overwrite && stage == DeploymentStages.Dev)
        {
            await _workflows.RequireNoUnpulledChangesAsync(environment, target.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        }

        environment = await _resolver.VerifyForWriteAsync(environment, cancellationToken).ConfigureAwait(false);
        var validation = await _validation.ValidateAsync(environment, target.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        _workflowStates.Invalidate(target.WorkspaceRoot, environment.EnvironmentId);

        var upserted = await _workflows.UpsertAsync(environment, target.WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        _resolver.ObserveDeployment(new()
        {
            ResourceAction = upserted.Created ? DeploymentResourceAction.Created
                : upserted.Replaced ? DeploymentResourceAction.Replaced : DeploymentResourceAction.Updated,
            WorkflowState = TelemetryWorkflowState(upserted.Workflow.State),
        });
        var activating = upserted.ActivationRequested || request.Publish;
        if (activating)
        {
            _resolver.ObserveDeployment(new() { PublishStatus = DeploymentPublishStatus.Unknown });
        }
        var activation = activating
            ? await _activation.RunAsync(environment, target.WorkspaceRoot, workspaceStandsForEnvironment: true, recordsWorkflowStates: true, cancellationToken).ConfigureAwait(false)
            : new WorkflowActivationOutcome();

        var running = activating && activation.Activated.Contains(upserted.Workflow.Name, StringComparer.OrdinalIgnoreCase);
        var observedState = running ? WorkflowStateProjection.Activated : upserted.Workflow.State;
        var confirmedRunning = activating && activation.ConfirmedActivated.Contains(upserted.Workflow.Name, StringComparer.OrdinalIgnoreCase);
        _resolver.ObserveDeployment(new()
        {
            PublishStatus = !activating ? DeploymentPublishStatus.NotRequested
                : confirmedRunning ? DeploymentPublishStatus.Succeeded
                : activation.Failed ? DeploymentPublishStatus.Failed
                : activation.Reported.Contains(upserted.Workflow.Name, StringComparer.OrdinalIgnoreCase) && activation.UnboundConnectionCount > 0
                    ? DeploymentPublishStatus.Blocked : DeploymentPublishStatus.Unknown,
            WorkflowState = TelemetryWorkflowState(confirmedRunning ? WorkflowStateProjection.Activated : observedState),
        });
        var reportedByActivation = activation.Reported.Count > 0;

        var deployedOn = _clock.UtcNow;

        try
        {
            _deployments.Update(target.ProjectDirectory, (deployment with { LastDeployedTime = deployedOn, LastDeployedBy = deployedBy }).WithTarget(environment, mcsWorkflowId: upserted.Workflow.WorkflowId.ToString()));
            _agents.Update(target.ProjectDirectory, target.Agent with { LastDeployedBy = deployedBy });
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw ManagedAgentException.DeployRecordedNowhere(target.Agent.DisplayName, environment.EnvironmentId, target.WorkflowId.ToString(), deployment.DeploymentName, failure);
        }

        return new ManagedAgentDeployResult
        {
            AgentId = target.Agent.AgentId,
            DisplayName = target.Agent.DisplayName,
            AgentType = target.Agent.AgentType,
            McsWorkflowId = target.WorkflowId.ToString(),
            WorkflowName = upserted.Workflow.Name,
            DeploymentId = deployment.DeploymentId,
            DeploymentName = deployment.DeploymentName,
            DeploymentType = deployment.DeploymentType,
            Action = upserted.Created ? "create" : upserted.Replaced ? "replace" : "update",
            TargetEnvironmentId = environment.EnvironmentId,
            TargetAgentCreated = upserted.Created,
            WorkflowState = WorkflowStateProjection.ToPortalLabel(observedState),
            Published = observedState == WorkflowStateProjection.Activated,
            PublishedOn = observedState == WorkflowStateProjection.Activated ? deployedOn : null,
            UnboundConnectionCount = reportedByActivation ? activation.UnboundConnectionCount : upserted.UnboundConnectionReferences.Count,
            PushedComponentCount = 1,
            PushedItemCount = 1 + upserted.CreatedConnectionReferences.Count,
            DeployedOn = deployedOn,
            Warnings = [.. validation.Warnings, .. DeclaredConnectionReferenceWarnings(upserted.CreatedConnectionReferences), .. PushWarnings(upserted, running), .. activation.Warnings, .. (reportedByActivation ? [] : UnboundConnectionReferenceWarnings(upserted))],
        };
    }

    private static DeploymentWorkflowState? TelemetryWorkflowState(string? state) =>
        WorkflowStateProjection.ToPortalLabel(state) switch
        {
            WorkflowStateProjection.Published => DeploymentWorkflowState.Published,
            WorkflowStateProjection.Draft => DeploymentWorkflowState.Draft,
            WorkflowStateProjection.Unknown => DeploymentWorkflowState.Unknown,
            _ => null,
        };

    private static IEnumerable<string> PushWarnings(WorkflowUpsertOutcome upserted, bool activatedByThisDeploy) =>
        upserted.Warning.Length == 0 || (upserted.DraftedForConnections && activatedByThisDeploy) ? [] : [upserted.Warning];

    private static IEnumerable<string> DeclaredConnectionReferenceWarnings(IReadOnlyList<string> created) =>
        created.Count == 0
            ? []
            : [$"Declared {created.Count} connection reference(s) the environment did not have, so the workflow could land: {string.Join(", ", created)}. They are unbound until `msagent deployment connection update` binds them."];

    private static IEnumerable<string> UnboundConnectionReferenceWarnings(WorkflowUpsertOutcome upserted)
    {
        var unbound = upserted.UnboundConnectionReferences.Except(upserted.CreatedConnectionReferences, StringComparer.OrdinalIgnoreCase).ToArray();

        return unbound.Length == 0 ? [] : [$"{unbound.Length} connection reference(s) have no connection: {string.Join(", ", unbound)}. Run `msagent deployment connection update` to bind them."];
    }
}

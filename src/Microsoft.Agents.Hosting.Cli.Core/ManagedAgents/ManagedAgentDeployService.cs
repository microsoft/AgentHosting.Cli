using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;

/// <summary>
/// <c>msagent agent deploy</c>: the only verb that creates or updates a cloud agent.
/// </summary>
public sealed class ManagedAgentDeployService
{
    private readonly ManagedAgentResolver _resolver;
    private readonly IManagedAgentRegistry _agents;
    private readonly IAgentDeploymentRegistry _deployments;
    private readonly CopilotEnvironmentResolver _environmentResolver;
    private readonly CopilotWorkspaceLocator _workspaceLocator;
    private readonly CopilotWorkspaceService _workspaces;
    private readonly CopilotProjectIdentityReader _projectIdentities;
    private readonly ICopilotWorkspaceAttachPort _attach;
    private readonly ICopilotCatalogPort _catalog;
    private readonly CopilotCatalogService _catalogService;
    private readonly ManagedAgentPrincipalResolver _principals;
    private readonly WorkflowActivationPass _workflowActivation;
    private readonly CopilotAgentName _agentNames;
    private readonly IClock _clock;
    private readonly IProgressStatus _progress;

    /// <summary>Creates the service.</summary>
    /// <param name="resolver">Resolves records from selectors.</param>
    /// <param name="agents">The managed-agent table.</param>
    /// <param name="deployments">The deployment table.</param>
    /// <param name="environmentResolver">Resolves the target environment.</param>
    /// <param name="workspaceLocator">Reads the project's cloud baseline when it has one.</param>
    /// <param name="workspaces">Pushes workspace content, with the conflict gate.</param>
    /// <param name="projectIdentities">Reads the project's declared identity.</param>
    /// <param name="attach">Creates or adopts the cloud agent and binds the workspace to it.</param>
    /// <param name="catalog">Verifies the agent a bound workspace points at still exists.</param>
    /// <param name="catalogService">Publishes the pushed content.</param>
    /// <param name="principals">Resolves the signed-in operator recorded as the deployer.</param>
    /// <param name="workflowActivation">Activates the workflows the push left as drafts.</param>
    /// <param name="agentNames">Refuses a display name Copilot Studio would refuse for an agent the deploy may create.</param>
    /// <param name="clock">Timestamps the deploy.</param>
    /// <param name="progress">Shows the deploy's current step while it runs.</param>
    public ManagedAgentDeployService(ManagedAgentResolver resolver, IManagedAgentRegistry agents, IAgentDeploymentRegistry deployments, CopilotEnvironmentResolver environmentResolver, CopilotWorkspaceLocator workspaceLocator, CopilotWorkspaceService workspaces, CopilotProjectIdentityReader projectIdentities, ICopilotWorkspaceAttachPort attach, ICopilotCatalogPort catalog, CopilotCatalogService catalogService, ManagedAgentPrincipalResolver principals, WorkflowActivationPass workflowActivation, CopilotAgentName agentNames, IClock clock, IProgressStatus? progress = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _agents = agents ?? throw new ArgumentNullException(nameof(agents));
        _deployments = deployments ?? throw new ArgumentNullException(nameof(deployments));
        _environmentResolver = environmentResolver ?? throw new ArgumentNullException(nameof(environmentResolver));
        _workspaceLocator = workspaceLocator ?? throw new ArgumentNullException(nameof(workspaceLocator));
        _workspaces = workspaces ?? throw new ArgumentNullException(nameof(workspaces));
        _projectIdentities = projectIdentities ?? throw new ArgumentNullException(nameof(projectIdentities));
        _attach = attach ?? throw new ArgumentNullException(nameof(attach));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _principals = principals ?? throw new ArgumentNullException(nameof(principals));
        _workflowActivation = workflowActivation ?? throw new ArgumentNullException(nameof(workflowActivation));
        _agentNames = agentNames ?? throw new ArgumentNullException(nameof(agentNames));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _progress = progress ?? NoProgressStatus.Instance;
    }

    /// <summary>
    /// Deploys the local project to a deployment slot.
    ///
    /// A push that reports warnings still records the deploy: promoting an agent uploads its flows
    /// before their connection references are bound in the target, and the service refuses to activate
    /// a flow whose connection is not yet valid, so failing here would make promotion impossible.
    /// <c>--publish</c> is withheld only for content that did not land, never for a notice such as
    /// adopting an agent that already existed, which every repeat promotion reports.
    /// </summary>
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

        var projectDirectory = _resolver.ResolveProjectDirectory(request.Project);
        var (owner, deployment) = _resolver.ResolveAgentDeployment(projectDirectory, request.AgentId, request.AgentName, request.DeploymentId, request.DeploymentName, requireExplicitDeployment: true);
        var agent = ManagedAgentResolver.RequireMcsAgent(owner, "msagent agent deploy");
        var stage = deployment.RequireStage();
        _resolver.ObserveDeployment(new() { DeploymentType = stage });
        var workspaceDirectory = _resolver.ResolveAgentWorkspaceDirectory(projectDirectory, agent);
        var workspace = await _workspaceLocator.FindAsync(workspaceDirectory, cancellationToken).ConfigureAwait(false);
        var target = await _environmentResolver.ResolveAsync(ManagedAgentResolver.TargetEnvironmentId(agent, deployment),
            McsDeploymentFields.Coordinates(deployment, workspace), cancellationToken).ConfigureAwait(false);
        target = await _principals.BindActorAsync(target, cancellationToken).ConfigureAwait(false);
        var deployedBy = await _principals.ResolveActorAsync(target, cancellationToken).ConfigureAwait(false);

        var notices = new List<string>();
        var blockers = new List<string>();
        var componentWarnings = new List<string>();
        var identity = _projectIdentities.Require(workspaceDirectory, agent.AgentId);

        if (identity.AuthoringMode == CopilotAuthoringModes.CliCopilot)
        {
            RequireSchemaName(request.SchemaName, identity.SchemaName, StringComparison.Ordinal, $"{AgentConfigLocator.ProjectSettingsFileName} declares schema name {identity.SchemaName}, and Copilot Studio requires a CLI agent to carry the schema name its settings declare. Remove --schema-name, or change schemaName in {AgentConfigLocator.ProjectSettingsFileName}.");
        }

        var schemaName = string.IsNullOrWhiteSpace(request.SchemaName) ? identity.SchemaName : request.SchemaName.Trim();
        _resolver.ObserveMcsAgentSchemaName(schemaName);
        target = await _environmentResolver.VerifyForWriteAsync(target, cancellationToken).ConfigureAwait(false);
        var action = ChooseAction(workspace, target.EnvironmentId);

        if (action == "push")
        {
            if (await _catalog.FindAgentAsync(target, workspace!.AgentId, cancellationToken).ConfigureAwait(false) is { } bound)
            {
                RequireBoundAgentMatches(bound, schemaName, target.EnvironmentId, workspaceDirectory);
            }
            else
            {
                notices.Add($"This directory was connected to agent {workspace.AgentId} in {target.EnvironmentId}, which no longer exists. It was reconnected.");
                action = "reattach";
            }
        }

        var promotes = !request.Retarget && !ManagedAgentResolver.IsHomeEnvironment(agent, target.EnvironmentId) && !ManagedAgentResolver.WorkspaceStandsFor(workspace, agent, target.EnvironmentId);

        if (promotes)
        {
            RequireSchemaName(request.SchemaName, identity.SchemaName, StringComparison.OrdinalIgnoreCase, $"this workspace declares {identity.SchemaName}, and a deploy to another environment leaves the workspace as it is, so it deploys under that name. Remove --schema-name, or deploy with --retarget to deploy from the workspace itself, as earlier builds did.");
        }

        using var overlay = promotes ? _workspaceLocator.BeginOverlay() : null;
        var mayOverwriteCloud = request.Overwrite || stage != DeploymentStages.Dev;
        string targetAgentId;
        var targetAgentCreated = false;

        if (action == "push")
        {
            WorkspaceConnectionVerifier.RequireOriginMatches(workspace!, target);
            targetAgentId = workspace!.AgentId;
            _resolver.ObserveMcsAgentTarget(targetAgentId, target.EnvironmentId);
        }
        else
        {
            _agentNames.Require(identity.DisplayName, $"The display name in {AgentConfigLocator.ProjectSettingsFileName}");

            var adoptable = await RequireAdoptableTargetAsync(target, agent, deployment, schemaName, request.Overwrite, cancellationToken).ConfigureAwait(false);

            var attached = await _attach.AttachAsync(
                new CopilotAttachCommand
                {
                    Environment = target,
                    ProjectDirectory = workspaceDirectory,
                    DisplayName = identity.DisplayName,
                    SchemaName = schemaName,
                    AllowRetarget = workspace is not null,
                    ExpectedAgentId = adoptable,
                    OverwriteSharedEnvironmentVariables = request.Overwrite,
                    OverwriteCustomConnectors = mayOverwriteCloud,
                },
                cancellationToken).ConfigureAwait(false);

            _resolver.ObserveMcsAgentTarget(attached.AgentId, target.EnvironmentId);
            if (attached.AgentCreated)
            {
                _resolver.ObserveDeployment(new() { ResourceAction = DeploymentResourceAction.Created });
            }
            if (overlay is not null && attached.AgentCreated && !string.Equals(attached.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase))
            {
                throw await DeleteRenamedAgentAsync(target, attached, schemaName, cancellationToken).ConfigureAwait(false);
            }
            if (attached.AgentCreated || !string.Equals(attached.AgentId, agent.McsAgentId, StringComparison.OrdinalIgnoreCase))
            {
                agent = RecordDeployedAgent(projectDirectory, agent with { McsAgentId = attached.AgentId, McsSchemaName = attached.SchemaName }, target.EnvironmentId, deployment.DeploymentName, deployedSlot: null);
            }

            targetAgentId = attached.AgentId;
            targetAgentCreated = attached.AgentCreated;
            schemaName = attached.SchemaName;
            _resolver.ObserveMcsAgentSchemaName(schemaName);
            componentWarnings.AddRange(attached.Warnings);
            notices.AddRange(attached.Notices);

            if (adoptable is not null && (overlay is null || deployment.LastDeployedTime is null))
            {
                notices.Add($"An agent already carried the schema name {schemaName} in {target.EnvironmentId}; it was adopted rather than duplicated.");
            }
        }

        _progress.Report("Pushing changes");
        var pushed = await PushAsync(projectDirectory, workspaceDirectory, overlay, mayOverwriteCloud || targetAgentCreated, request.Overwrite, mayOverwriteCloud, target, schemaName, DescribeTarget(action, targetAgentCreated), cancellationToken).ConfigureAwait(false);
        _resolver.ObserveDeployment(new()
        {
            ResourceAction = targetAgentCreated ? DeploymentResourceAction.Created
                : pushed.HasChanges ? DeploymentResourceAction.Updated
                : DeploymentResourceAction.UpdatedNoChange,
        });
        var deployedOn = _clock.UtcNow;

        var activation = await _workflowActivation.RunAsync(target, workspaceDirectory, workspaceStandsForEnvironment: overlay is null, recordsWorkflowStates: overlay is null, ConnectionCommandHints.ServicePrincipalUpdate(target, request.Project, agent.AgentId, deployment.DeploymentId, string.Equals(schemaName, identity.SchemaName, StringComparison.OrdinalIgnoreCase) ? null : schemaName), cancellationToken).ConfigureAwait(false);

        componentWarnings.AddRange(pushed.Warnings);
        blockers.AddRange(ExceptSupersededWorkflows(componentWarnings, activation.Reported.Count > 0));
        blockers.AddRange(pushed.CollectionWarnings);
        blockers.AddRange(activation.Warnings);
        RecordDeployedAgent(projectDirectory, agent with { LastDeployedBy = deployedBy, McsAgentId = targetAgentId, McsSchemaName = schemaName }, target.EnvironmentId, deployment.DeploymentName, (deployment with { LastDeployedTime = deployedOn, LastDeployedBy = deployedBy }).WithTarget(target, targetAgentId));

        var result = new ManagedAgentDeployResult
        {
            AgentId = agent.AgentId,
            DisplayName = agent.DisplayName,
            DeploymentId = deployment.DeploymentId,
            DeploymentName = deployment.DeploymentName,
            DeploymentType = deployment.DeploymentType,
            Action = overlay is null ? action : ManagedAgentDeployResult.PromoteAction,
            TargetEnvironmentId = target.EnvironmentId,
            WorkspaceEnvironmentId = overlay is null ? target.EnvironmentId : string.IsNullOrWhiteSpace(workspace?.EnvironmentId) ? null : workspace.EnvironmentId,
            TargetMcsAgentId = targetAgentId,
            SchemaName = schemaName,
            TargetAgentCreated = targetAgentCreated,
            PushedComponentCount = pushed.ComponentCount,
            UploadedFileCount = pushed.UploadedFileCount,
            AuxiliaryChangeCount = pushed.AuxiliaryCount,
            PushedItemCount = pushed.PushedItemCount,
            DeployedOn = deployedOn,
            UnboundConnectionCount = activation.UnboundConnectionCount,
            Warnings = [.. blockers.Concat(notices).Distinct(StringComparer.Ordinal)],
        };

        if (request.Publish && (pushed.ConnectorFailures.Count > 0 || blockers.Count > 0))
        {
            _resolver.ObserveDeployment(new() { PublishStatus = DeploymentPublishStatus.Blocked });
        }

        if (pushed.ConnectorFailures.Count > 0)
        {
            throw ManagedAgentException.CustomConnectorPushFailed(result, pushed.ConnectorFailures);
        }

        if (!request.Publish)
        {
            return result;
        }

        if (blockers.Count > 0)
        {
            throw ManagedAgentException.PublishWithheldAfterIncompletePush(schemaName, target.EnvironmentId, deployment.DeploymentName, [.. blockers.Distinct(StringComparer.Ordinal)]);
        }

        return await PublishAsync(result, target, targetAgentId, cancellationToken).ConfigureAwait(false);
    }

    private static void RequireSchemaName(string? requestedSchemaName, string requiredSchemaName, StringComparison comparison, string reason)
    {
        if (!string.IsNullOrWhiteSpace(requestedSchemaName) && !string.Equals(requestedSchemaName.Trim(), requiredSchemaName, comparison))
        {
            throw new UsageException($"--schema-name {requestedSchemaName.Trim()} cannot be used: {reason}");
        }
    }

    private async Task<ManagedAgentException> DeleteRenamedAgentAsync(CopilotEnvironmentContext target, CopilotAttachOutcome attached, string schemaName, CancellationToken cancellationToken)
    {
        try
        {
            await _catalog.DeleteAgentAsync(target, attached.AgentId, cancellationToken).ConfigureAwait(false);

            return ManagedAgentException.PromoteRenamedAgent(target.EnvironmentId, attached.SchemaName, schemaName, attached.AgentId, deleteFailureReason: null);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return ManagedAgentException.PromoteRenamedAgent(target.EnvironmentId, attached.SchemaName, schemaName, attached.AgentId, failure.Message);
        }
    }

    private ManagedAgentRecord RecordDeployedAgent(string projectDirectory, ManagedAgentRecord deployedAgent, string environmentId, string deploymentName, AgentDeploymentRecord? deployedSlot)
    {
        try
        {
            if (deployedSlot is not null)
            {
                _deployments.Update(projectDirectory, deployedSlot);
            }

            return _agents.Update(projectDirectory, deployedAgent);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw deployedSlot is null ? ManagedAgentException.DeployRecordedNowhereBeforePush(deployedAgent.McsSchemaName!, environmentId, deployedAgent.McsAgentId!, deploymentName, failure) : ManagedAgentException.DeployRecordedNowhere(deployedAgent.McsSchemaName!, environmentId, deployedAgent.McsAgentId!, deploymentName, failure);
        }
    }

    /// <summary>
    /// Drops the per-workflow state claims the activation pass has since replaced with its counts.
    /// </summary>
    /// <param name="warnings">The warnings attaching and pushing the agent's workspace produced.</param>
    /// <param name="passReported">Whether the activation pass observed any workflow.</param>
    /// <returns>The warnings the pass does not supersede.</returns>
    private static IEnumerable<string> ExceptSupersededWorkflows(IReadOnlyList<string> warnings, bool passReported) =>
        passReported ? warnings.Where(warning => !DeployWarningText.IsRestatedByWorkflowCounts(warning)) : warnings;

    private async Task<(int ComponentCount, int UploadedFileCount, int AuxiliaryCount, int PushedItemCount, IReadOnlyList<string> Warnings, IReadOnlyList<string> CollectionWarnings, IReadOnlyList<CopilotConnectorFailure> ConnectorFailures, bool HasChanges)> PushAsync(string projectDirectory, string workspaceDirectory, ICopilotWorkspaceOverlay? overlay, bool overwrite, bool overwriteSharedEnvironmentVariables, bool overwriteCustomConnectors, CopilotEnvironmentContext target, string schemaName, string targetDescription, CancellationToken cancellationToken)
    {
        var environmentId = target.EnvironmentId;
        var collectionWarnings = new List<string>();
        var connectorFailures = new List<CopilotConnectorFailure>();
        var componentCount = 0;
        var uploadedFileCount = 0;
        var auxiliaryCount = 0;
        var pushedItemCount = 0;
        var hasChanges = false;
        var collections = _resolver.ResolveComponentCollectionDirectories(projectDirectory, workspaceDirectory);

        collectionWarnings.AddRange(collections.Missing.Select(declared => $"The component collection declared as '{declared}' was not pushed: it holds no project inside this one."));

        foreach (var collection in collections.Found)
        {
            if (overlay is not null && HoldsWorkspace(overlay, collection, workspaceDirectory))
            {
                collectionWarnings.Add($"The component collection in {collection} was not pushed: it holds the agent's workspace, which a deploy to another environment leaves as it is. Deploy with --retarget to push it to {environmentId}.");
                continue;
            }

            var collectionWorkspace = await _workspaceLocator.FindAsync(collection, cancellationToken).ConfigureAwait(false);

            if (collectionWorkspace is null || !string.Equals(collectionWorkspace.EnvironmentId, environmentId, StringComparison.OrdinalIgnoreCase))
            {
                collectionWarnings.Add($"The component collection in {collection} was not pushed: it is not connected to {environmentId}.");
                continue;
            }

            overlay?.WriteThrough(collection);
            var pushedCollection = await PushWorkspaceAsync(collection, overwrite, overwriteSharedEnvironmentVariables, overwriteCustomConnectors, target, schemaName, targetDescription, cancellationToken).ConfigureAwait(false);
            componentCount += pushedCollection.ComponentCount;
            uploadedFileCount += pushedCollection.UploadedFileCount;
            auxiliaryCount += pushedCollection.AuxiliaryCount;
            pushedItemCount += pushedCollection.PushedItemCount;
            hasChanges |= pushedCollection.HasChanges;
            collectionWarnings.AddRange(pushedCollection.Warnings);
            connectorFailures.AddRange(pushedCollection.ConnectorFailures.Select(failure => failure with { Reason = $"Component collection in {collection}: {failure.Reason}" }));
        }

        var pushed = await PushWorkspaceAsync(workspaceDirectory, overwrite, overwriteSharedEnvironmentVariables, overwriteCustomConnectors, target, schemaName, targetDescription, cancellationToken).ConfigureAwait(false);
        connectorFailures.AddRange(pushed.ConnectorFailures);

        return (componentCount + pushed.ComponentCount, uploadedFileCount + pushed.UploadedFileCount, auxiliaryCount + pushed.AuxiliaryCount, pushedItemCount + pushed.PushedItemCount, pushed.Warnings, collectionWarnings, connectorFailures, hasChanges || pushed.HasChanges);
    }

    private static bool HoldsWorkspace(ICopilotWorkspaceOverlay overlay, string collection, string workspaceDirectory) => overlay.IsAtOrUnder(workspaceDirectory, collection) || overlay.IsAtOrUnder(AgentConfigLocator.PhysicalPath(workspaceDirectory), AgentConfigLocator.PhysicalPath(collection));

    private async Task<(int ComponentCount, int UploadedFileCount, int AuxiliaryCount, int PushedItemCount, IReadOnlyList<string> Warnings, IReadOnlyList<CopilotConnectorFailure> ConnectorFailures, bool HasChanges)> PushWorkspaceAsync(string workspaceDirectory, bool overwrite, bool overwriteSharedEnvironmentVariables, bool overwriteCustomConnectors, CopilotEnvironmentContext target, string schemaName, string targetDescription, CancellationToken cancellationToken)
    {
        try
        {
            var pushed = await _workspaces.PushForEnvironmentAsync(
                new CopilotPushRequest { ProjectDirectory = workspaceDirectory, Overwrite = overwrite, OverwriteSharedEnvironmentVariables = overwriteSharedEnvironmentVariables, OverwriteCustomConnectors = overwriteCustomConnectors },
                target,
                cancellationToken).ConfigureAwait(false);

            return (pushed.ComponentCount, pushed.UploadedFileCount, pushed.AuxiliaryChangeCount, pushed.PushedItemCount, pushed.Warnings, pushed.ConnectorFailures, pushed.Status == "pushed");
        }
        catch (CopilotStudioException failure) when (
            failure.ErrorKind is CopilotErrorKinds.PushConflictsRequirePull or CopilotErrorKinds.RemoteChangedDuringPush or CopilotErrorKinds.SharedEnvironmentVariablesRequireOverwrite or CopilotErrorKinds.WorkspaceFilesUnreadable or CopilotErrorKinds.WorkflowToolIdEmpty or CopilotErrorKinds.MissingConnectionReference)
        {
            throw;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw ManagedAgentException.DeployIncomplete("push", schemaName, target.EnvironmentId, targetDescription, failure);
        }
    }

    private static string ChooseAction(CopilotWorkspaceInfo? workspace, string targetEnvironmentId) => workspace is null
        ? "reattach"
        : string.Equals(workspace.EnvironmentId, targetEnvironmentId, StringComparison.OrdinalIgnoreCase) ? "push" : "retarget";

    /// <summary>
    /// Rejects a push whose workspace is bound to an agent that is not the one the workspace describes,
    /// or to one that cannot be written to at all.
    /// </summary>
    private static void RequireBoundAgentMatches(CopilotAgentSummary bound, string schemaName, string environmentId, string workspaceDirectory)
    {
        if (!string.Equals(bound.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase))
        {
            throw ManagedAgentException.WorkspaceIdentityMismatch(schemaName, bound.SchemaName, bound.AgentId, workspaceDirectory);
        }

        if (bound.IsManaged)
        {
            throw ManagedAgentException.TargetAgentIsReadOnly(schemaName, environmentId);
        }
    }


    /// <summary>
    /// Agent to adopt, and returns the identity the adoption is pinned to.
    /// </summary>
    /// <param name="target">The environment being deployed to.</param>
    /// <param name="agent">The record being deployed.</param>
    /// <param name="deployment">The slot being deployed.</param>
    /// <param name="schemaName">The schema name the deploy will use.</param>
    /// <param name="acknowledged">Whether the operator passed <c>--overwrite</c>.</param>
    /// <param name="cancellationToken">Cancels the lookups.</param>
    /// <returns>The agent to adopt, or <see langword="null"/> when the schema name is free.</returns>
    private async Task<string?> RequireAdoptableTargetAsync(CopilotEnvironmentContext target, ManagedAgentRecord agent, AgentDeploymentRecord deployment, string schemaName, bool acknowledged, CancellationToken cancellationToken)
    {
        if (await _catalog.ResolveAgentIdAsync(target, schemaName, cancellationToken).ConfigureAwait(false) is not { } candidateId
            || await _catalog.FindAgentAsync(target, candidateId, cancellationToken).ConfigureAwait(false) is not { } existing)
        {
            return null;
        }

        if (existing.IsManaged)
        {
            throw ManagedAgentException.TargetAgentIsReadOnly(schemaName, target.EnvironmentId);
        }

        return acknowledged || ManagedAgentResolver.ProjectOwns(agent, deployment, schemaName, existing.AgentId)
            ? existing.AgentId
            : throw ManagedAgentException.UnverifiedAgentInTarget(schemaName, target.EnvironmentId, existing.AgentId);
    }

    private static string DescribeTarget(string action, bool agentCreated) => action switch
    {
        "push" => "was already connected to this workspace",
        _ => agentCreated ? "was created" : "was adopted",
    };

    /// <summary>
    /// Publishes the pushed content. A publish failure never undoes the push, so it is reported as a
    /// failure that names the draft rather than as a deploy that did not happen.
    /// </summary>
    private async Task<ManagedAgentDeployResult> PublishAsync(ManagedAgentDeployResult result, CopilotEnvironmentContext target, string targetAgentId, CancellationToken cancellationToken)
    {
        _progress.Report("Publishing");

        try
        {
            _resolver.ObserveDeployment(new() { PublishStatus = DeploymentPublishStatus.Unknown });
            var published = await _catalogService.PublishAsync(
                new CopilotPublishRequest { Bot = targetAgentId, Environment = target.EnvironmentId, Force = true },
                target, cancellationToken).ConfigureAwait(false);

            _resolver.ObserveDeployment(new() { PublishStatus = DeploymentPublishStatus.Succeeded });
            return result with { Published = true, PublishedOn = published.PublishedOn };
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            _resolver.ObserveDeployment(new() { PublishStatus = DeploymentPublishStatus.Failed });
            throw ManagedAgentException.PublishFailedAfterPush(result.SchemaName ?? result.DisplayName, target.EnvironmentId, result.DeploymentName, failure.Message);
        }
    }
}

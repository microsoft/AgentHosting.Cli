using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;

/// <summary>What a connection verb resolved its selectors to.</summary>
/// <param name="Agent">The managed-agent record the deployment belongs to.</param>
/// <param name="Deployment">The deployment the verb addresses.</param>
/// <param name="Environment">The environment the deployment targets.</param>
/// <param name="WorkspaceDirectory">The agent workspace on disk.</param>
/// <param name="TargetAgentId">The deployed agent in the target environment.</param>
/// <param name="WorkspaceStandsForEnvironment">Whether the workspace stands for the target's environment, so the command may write that environment's state into it.</param>
/// <param name="EnvironmentWorkspaceStandsFor">The environment the workspace stands for, which is the target's for a standalone workflow.</param>
public sealed record AgentDeploymentConnectionTarget(
    ManagedAgentRecord Agent,
    AgentDeploymentRecord Deployment,
    CopilotEnvironmentContext Environment,
    string WorkspaceDirectory,
    string TargetAgentId,
    bool WorkspaceStandsForEnvironment,
    string EnvironmentWorkspaceStandsFor);

/// <summary>The deployment, environment and workspace a verb acts on, without a deployed agent.</summary>
/// <param name="Agent">The registered agent the deployment belongs to.</param>
/// <param name="Deployment">The deployment slot the verb addresses.</param>
/// <param name="Environment">The environment the deployment targets.</param>
/// <param name="WorkspaceDirectory">The workspace holding the agent's content.</param>
/// <param name="WorkspaceStandsForEnvironment">Whether the workspace stands for the target's environment, so the command may write that environment's state into it.</param>
/// <param name="EnvironmentWorkspaceStandsFor">The environment the workspace stands for, which is the target's for a standalone workflow.</param>
public sealed record AgentDeploymentWorkspaceTarget(
    ManagedAgentRecord Agent,
    AgentDeploymentRecord Deployment,
    CopilotEnvironmentContext Environment,
    string WorkspaceDirectory,
    bool WorkspaceStandsForEnvironment,
    string EnvironmentWorkspaceStandsFor);

/// <summary>
/// Resolves the selectors every <c>connection</c> verb shares, so the read and write paths cannot
/// disagree about which deployment, environment or workspace they are acting on.
/// </summary>
public sealed class AgentDeploymentConnectionResolver
{
    private readonly ManagedAgentResolver _resolver;
    private readonly CopilotEnvironmentResolver _environmentResolver;
    private readonly CopilotProjectIdentityReader _projectIdentities;
    private readonly ICopilotCatalogPort _catalog;
    private readonly IWorkflowWorkspacePort _workflowWorkspace;
    private readonly CopilotWorkspaceLocator _workspaceLocator;

    /// <summary>Creates the resolver.</summary>
    /// <param name="resolver">Resolves records and deployments from selectors.</param>
    /// <param name="environmentResolver">Resolves the deployment's environment.</param>
    /// <param name="projectIdentities">Reads the project's declared schema name.</param>
    /// <param name="catalog">Resolves the deployed agent in the target environment.</param>
    /// <param name="workflowWorkspace">Finds the workflows a workspace holds.</param>
    /// <param name="workspaceLocator">Reads the environment the workspace is connected to, and holds Sync's writes for another one.</param>
    public AgentDeploymentConnectionResolver(ManagedAgentResolver resolver, CopilotEnvironmentResolver environmentResolver, CopilotProjectIdentityReader projectIdentities, ICopilotCatalogPort catalog, IWorkflowWorkspacePort workflowWorkspace, CopilotWorkspaceLocator workspaceLocator)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _environmentResolver = environmentResolver ?? throw new ArgumentNullException(nameof(environmentResolver));
        _projectIdentities = projectIdentities ?? throw new ArgumentNullException(nameof(projectIdentities));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _workflowWorkspace = workflowWorkspace ?? throw new ArgumentNullException(nameof(workflowWorkspace));
        _workspaceLocator = workspaceLocator ?? throw new ArgumentNullException(nameof(workspaceLocator));
    }

    /// <summary>Resolves one request's selectors.</summary>
    /// <param name="request">The command input.</param>
    /// <param name="verb">The verb named in usage and remediation messages.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <param name="changesDeclaredReferences">Whether the verb changes the connection references the agent declares, which only the environment the workspace stands for may do.</param>
    /// <returns>The deployment, environment, workspace and deployed agent the verb acts on.</returns>
    public async Task<AgentDeploymentConnectionTarget> ResolveAsync(IAgentDeploymentConnectionSelector request, string verb, CancellationToken cancellationToken, bool changesDeclaredReferences = false)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workspace = await ResolveWorkspaceAsync(request, verb, cancellationToken, changesDeclaredReferences).ConfigureAwait(false);

        if (workspace.Agent.AgentType == AgentTypes.McsWorkflow)
        {
            return new AgentDeploymentConnectionTarget(workspace.Agent, workspace.Deployment, workspace.Environment, workspace.WorkspaceDirectory, WorkflowProjectResolver.RequireMatchingWorkflow(_workflowWorkspace, workspace.WorkspaceDirectory, workspace.Agent).WorkflowId.ToString(), workspace.WorkspaceStandsForEnvironment, workspace.EnvironmentWorkspaceStandsFor);
        }

        var schemaName = string.IsNullOrWhiteSpace(request.SchemaName)
            ? _projectIdentities.Require(workspace.WorkspaceDirectory, workspace.Agent.AgentId).SchemaName
            : request.SchemaName.Trim();
        _resolver.ObserveMcsAgentSchemaName(schemaName);
        var targetAgentId = await _catalog.ResolveAgentIdAsync(workspace.Environment, schemaName, cancellationToken).ConfigureAwait(false)
            ?? throw NoTargetAgent(workspace.Agent, workspace.Deployment, schemaName, workspace.Environment.EnvironmentId);

        return new AgentDeploymentConnectionTarget(workspace.Agent, workspace.Deployment, workspace.Environment, workspace.WorkspaceDirectory, targetAgentId, workspace.WorkspaceStandsForEnvironment, workspace.EnvironmentWorkspaceStandsFor);
    }

    /// <summary>
    /// Resolves the deployment, environment and workspace, without looking up the deployed agent.
    /// </summary>
    /// <param name="request">The command input.</param>
    /// <param name="verb">The verb named in usage and remediation messages.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <param name="changesDeclaredReferences">Whether the verb changes the connection references the agent declares, which only the environment the workspace stands for may do.</param>
    /// <returns>The deployment, environment and workspace the verb acts on.</returns>
    /// <exception cref="UsageException">No deployment selector was supplied, or the verb changes declared references in an environment the workspace does not stand for.</exception>
    public async Task<AgentDeploymentWorkspaceTarget> ResolveWorkspaceAsync(IAgentDeploymentConnectionSelector request, string verb, CancellationToken cancellationToken, bool changesDeclaredReferences = false)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.DeploymentId) && string.IsNullOrWhiteSpace(request.DeploymentName))
        {
            throw new UsageException($"`{verb}` requires --deployment-id or --deployment-name. Connections are bound per deployment, so there is no active-environment fallback.");
        }

        var projectDirectory = _resolver.ResolveProjectDirectory(request.Project);
        var (owner, deployment) = _resolver.ResolveAgentDeployment(projectDirectory, request.AgentId, request.AgentName, request.DeploymentId, request.DeploymentName);
        var agent = ManagedAgentResolver.RequireMcsAgentOrWorkflow(owner, verb);

        var targetEnvironmentId = ManagedAgentResolver.TargetEnvironmentId(agent, deployment);
        var workspaceDirectory = _resolver.ResolveWorkspaceDirectory(projectDirectory, agent);
        var binding = agent.AgentType == AgentTypes.McsWorkflow
            ? null : await _workspaceLocator.FindAsync(workspaceDirectory, cancellationToken).ConfigureAwait(false);
        var environmentWorkspaceStandsFor = agent.AgentType == AgentTypes.McsWorkflow ? targetEnvironmentId : ManagedAgentResolver.EnvironmentWorkspaceStandsFor(binding, agent);
        var workspaceStandsForEnvironment = string.Equals(environmentWorkspaceStandsFor, targetEnvironmentId, StringComparison.OrdinalIgnoreCase);

        if (changesDeclaredReferences && !workspaceStandsForEnvironment)
        {
            throw new UsageException($"`{verb}` changes the connection references the agent declares, so it runs only for a deployment in {environmentWorkspaceStandsFor}. Run it for that deployment and deploy again, or deploy to {deployment.DeploymentName}{(ManagedAgentResolver.IsHomeEnvironment(agent, targetEnvironmentId) ? string.Empty : " with --retarget")} to connect the workspace there first.");
        }

        return new AgentDeploymentWorkspaceTarget(agent, deployment, await _environmentResolver.ResolveAsync(targetEnvironmentId,
            McsDeploymentFields.Coordinates(deployment, binding), cancellationToken).ConfigureAwait(false), workspaceDirectory, workspaceStandsForEnvironment, environmentWorkspaceStandsFor);
    }

    internal ICopilotWorkspaceOverlay? OverlayForEnvironment(bool workspaceStandsForEnvironment) => workspaceStandsForEnvironment ? null : _workspaceLocator.BeginOverlay();

    internal Task<CopilotEnvironmentContext> VerifyForWriteAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken) =>
        _environmentResolver.VerifyForWriteAsync(environment, cancellationToken);

    /// <summary>Finds the record identifier a request's agent selector stands for, looking a name up in the project without resolving anything else.</summary>
    /// <param name="request">The command input.</param>
    /// <returns>The identifier the request supplied or its name resolves to, or <see langword="null"/> when there is neither.</returns>
    public string? FindAgentId(IAgentDeploymentConnectionSelector request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return string.IsNullOrWhiteSpace(request.AgentName) ? request.AgentId : _resolver.FindAgent(_resolver.ResolveProjectDirectory(request.Project), request.AgentId, request.AgentName)?.AgentId;
    }

    /// <summary>
    /// Distinguishes an agent that was never deployed from one whose schema no longer resolves.
    /// </summary>
    private static ManagedAgentException NoTargetAgent(ManagedAgentRecord agent, AgentDeploymentRecord deployment, string schemaName, string environmentId) =>
        deployment.LastDeployedTime is null
            ? ManagedAgentException.NotDeployedYet(agent.DisplayName, agent.AgentId)
            : ManagedAgentException.TargetAgentMissing(schemaName, environmentId);
}

using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Operations;

/// <summary>Lists selectable runtime models in an MCS agent deployment's environment.</summary>
public sealed class AgentDeploymentAvailableModelsHandler(
    ManagedAgentResolver agents, CopilotEnvironmentResolver environments, IModelCatalogPort catalog)
    : ICommandHandler<AgentDeploymentAvailableModelsRequest, AgentDeploymentAvailableModelsResult>
{
    private const string Verb = "msagent deployment available-models";

    /// <inheritdoc />
    public async Task<AgentDeploymentAvailableModelsResult> HandleAsync(AgentDeploymentAvailableModelsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.DeploymentId) && string.IsNullOrWhiteSpace(request.DeploymentName))
        {
            throw new UsageException($"`{Verb}` requires --deployment-id or --deployment-name. No deployment or active environment is selected automatically.");
        }
        if (string.IsNullOrWhiteSpace(request.DeploymentId)
            && string.IsNullOrWhiteSpace(request.AgentId) && string.IsNullOrWhiteSpace(request.AgentName))
        {
            throw new UsageException($"`{Verb}` requires --agent-id or --agent-name with --deployment-name, or --deployment-id by itself.");
        }

        var project = agents.ResolveProjectDirectory(request.Project);
        var (owner, deployment) = agents.ResolveAgentDeployment(project, request.AgentId, request.AgentName,
            request.DeploymentId, request.DeploymentName);
        var agent = ManagedAgentResolver.RequireMcsAgent(owner, Verb);

        var environment = await environments.ResolveWithAgentManagementGatewayAsync(ManagedAgentResolver.TargetEnvironmentId(agent, deployment), cancellationToken).ConfigureAwait(false);
        var models = await catalog.ListModelsAsync(environment, cancellationToken).ConfigureAwait(false);
        return new AgentDeploymentAvailableModelsResult
        {
            AgentId = agent.AgentId,
            AgentDisplayName = agent.DisplayName,
            DeploymentId = deployment.DeploymentId,
            DeploymentName = deployment.DeploymentName,
            EnvironmentId = environment.EnvironmentId,
            Models = [.. models.Where(model => model.IsAvailableForSelection == true)],
            UnavailableModelCount = models.Count(model => model.IsAvailableForSelection == false),
            UnknownAvailabilityModelCount = models.Count(model => model.IsAvailableForSelection is null),
        };
    }
}

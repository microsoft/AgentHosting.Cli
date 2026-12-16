using Microsoft.Agents.Hosting.Cli.Commands.Common;
using Microsoft.Agents.Hosting.Cli.Commands.Groups;
using Microsoft.Agents.Hosting.Cli.Commands.Model;
using Microsoft.Agents.Hosting.Cli.Core.Operations;

namespace Microsoft.Agents.Hosting.Cli.Commands.Commands.Deployment;

/// <summary><c>msagent deployment available-models</c>.</summary>
[Command("available-models", Description = "List selectable runtime models in an MCS agent deployment's environment. MCSAgent only.", ParentGroup = typeof(DeploymentGroup), SortPriority = 60, TargetsAgent = true)]
public sealed class DeploymentAvailableModelsCommand : CommandBase<AgentDeploymentAvailableModelsRequest, AgentDeploymentAvailableModelsResult>
{
    /// <inheritdoc />
    public override IReadOnlyList<CommandSymbol> Symbols => DeploymentSelector.McsSymbols;

    /// <inheritdoc />
    public override IReadOnlyList<UsageRoute> UsageRoutes =>
    [
        new(UsageRoute.Agent, "--deployment-name") { Summary = "Read the named agent deployment's environment catalog" },
        new("--deployment-id") { Summary = "Read the environment catalog for a deployment identified by ID" },
    ];

    /// <inheritdoc />
    protected override AgentDeploymentAvailableModelsRequest Bind(ICommandInput input) => new()
    {
        Project = input.GetString("--project"),
        AgentId = input.GetString("--agent-id"),
        AgentName = input.GetString("--agent-name"),
        DeploymentId = input.GetString("--deployment-id"),
        DeploymentName = input.GetString("--deployment-name"),
    };
}

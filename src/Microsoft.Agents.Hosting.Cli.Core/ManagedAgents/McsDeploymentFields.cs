using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;

/// <summary>Reads and records the fields an MCS deployment carries, which are nullable only because a CodeAgent deployment shares the record.</summary>
public static class McsDeploymentFields
{
    internal static IReadOnlyList<EnvironmentCoordinates> Coordinates(
        AgentDeploymentRecord? deployment = null, CopilotWorkspaceInfo? workspace = null)
    {
        var coordinates = new List<EnvironmentCoordinates>();
        if (deployment?.EnvironmentId is { } id)
            coordinates.Add(new(id, deployment.TenantId, deployment.DataverseUrl));
        if (workspace is not null)
            coordinates.Add(new(workspace.EnvironmentId, workspace.TenantId, workspace.DataverseOrganization.AbsoluteUri));
        return coordinates;
    }

    /// <summary>The environment an MCS deployment targets, which the store guarantees is present.</summary>
    /// <param name="deployment">The stored deployment.</param>
    public static string McsEnvironmentId(this AgentDeploymentRecord deployment)
    {
        ArgumentNullException.ThrowIfNull(deployment);

        return deployment.EnvironmentId ?? throw new InvalidOperationException($"MCS deployment '{deployment.DeploymentId}' has no environment.");
    }

    /// <summary>The home environment an MCS deployment belongs to, which the store guarantees is present.</summary>
    /// <param name="deployment">The stored deployment.</param>
    public static string McsHomeEnvironmentId(this AgentDeploymentRecord deployment)
    {
        ArgumentNullException.ThrowIfNull(deployment);

        return deployment.HomeEnvironmentId ?? throw new InvalidOperationException($"MCS deployment '{deployment.DeploymentId}' has no home environment.");
    }

    /// <summary>Records what the deployment's target confirmed: its Dataverse organization and, when known, the agent or workflow it holds.</summary>
    /// <param name="deployment">The stored deployment.</param>
    /// <param name="target">The environment the deployment resolved to.</param>
    /// <param name="mcsAgentId">The Copilot Studio agent the target holds, or <see langword="null"/> to keep the recorded one.</param>
    /// <param name="mcsWorkflowId">The workflow the target holds, or <see langword="null"/> to keep the recorded one.</param>
    /// <returns>The deployment carrying the target's fields.</returns>
    public static AgentDeploymentRecord WithTarget(this AgentDeploymentRecord deployment, CopilotEnvironmentContext target, string? mcsAgentId = null, string? mcsWorkflowId = null)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(target);

        return deployment with { DataverseUrl = target.DataverseOrganization.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + "/", McsAgentId = CanonicalId(mcsAgentId) ?? deployment.McsAgentId, McsWorkflowId = CanonicalId(mcsWorkflowId) ?? deployment.McsWorkflowId };
    }

    private static string? CanonicalId(string? id) => string.IsNullOrWhiteSpace(id) ? null : Guid.TryParse(id, out var parsed) ? parsed.ToString("D") : id.Trim();
}

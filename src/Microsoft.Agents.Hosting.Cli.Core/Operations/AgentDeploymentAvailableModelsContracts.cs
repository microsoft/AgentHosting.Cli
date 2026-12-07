using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Operations;

/// <summary>Input for <c>msagent deployment available-models</c>.</summary>
public sealed record AgentDeploymentAvailableModelsRequest
{
    /// <summary>The project holding the agent and deployment records.</summary>
    public string? Project { get; init; }

    /// <summary>The owning agent's ID, preferred over its name.</summary>
    public string? AgentId { get; init; }

    /// <summary>The owning agent's name, used when no ID is supplied.</summary>
    public string? AgentName { get; init; }

    /// <summary>The deployment ID, preferred over its name.</summary>
    public string? DeploymentId { get; init; }

    /// <summary>The deployment name, resolved within the named agent.</summary>
    public string? DeploymentName { get; init; }
}

/// <summary>The environment runtime catalog addressed through an MCS agent deployment.</summary>
public sealed record AgentDeploymentAvailableModelsResult : ITextGridRenderable
{
    /// <summary>Output-envelope schema version.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>The operation status.</summary>
    public string Status { get; init; } = "models-listed";

    /// <summary>The registered agent's ID.</summary>
    public required string AgentId { get; init; }

    /// <summary>The registered agent's display name.</summary>
    public required string AgentDisplayName { get; init; }

    /// <summary>The selected deployment's ID.</summary>
    public required string DeploymentId { get; init; }

    /// <summary>The selected deployment's name.</summary>
    public required string DeploymentName { get; init; }

    /// <summary>The environment that was read.</summary>
    public required string EnvironmentId { get; init; }

    /// <summary>The service evaluates environment availability, not individual-agent eligibility.</summary>
    public string AvailabilityScope { get; init; } = "environment-runtime-catalog";

    /// <summary>Only models explicitly available for selection, in service order.</summary>
    public required IReadOnlyList<CopilotModelInfo> Models { get; init; }

    /// <summary>Catalog entries explicitly unavailable and excluded from the listing.</summary>
    public int UnavailableModelCount { get; init; }

    /// <summary>Catalog entries excluded because their availability was unconfirmed.</summary>
    public int UnknownAvailabilityModelCount { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines()
    {
        var lines = new List<string>
        {
            $"{Models.Count} selectable runtime model(s) in environment '{EnvironmentId}' for deployment '{DeploymentName}' of agent '{AgentDisplayName}'.",
            "Availability is environment-scoped, not an individual-agent eligibility evaluation.",
        };
        if (Models.Count > 0)
        {
            lines.AddRange(TextGrid.RenderTable(
                "Models",
                ["MODEL SERIES", "DISPLAY NAME", "PROVIDER", "RUNTIME DEFAULT", "NEW AGENT DEFAULT"],
                [.. Models.Select(model => new[]
                {
                    model.ModelSeries,
                    model.DisplayName,
                    TextGrid.DescribeOrDash(model.Provider),
                    TextGrid.DescribeOrDash(model.IsDefault?.ToString()),
                    TextGrid.DescribeOrDash(model.IsDefaultNewAgent?.ToString()),
                })]));
        }
        if (UnknownAvailabilityModelCount > 0)
        {
            lines.Add($"Warning: {UnknownAvailabilityModelCount} catalog model(s) omitted because selection availability was not reported.");
        }
        return lines;
    }
}

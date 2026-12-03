using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Operations;

/// <summary>Input for <c>msagent models list</c>.</summary>
public sealed record ModelListRequest
{
    /// <summary>The explicit environment to read.</summary>
    public required string EnvironmentId { get; init; }
}

/// <summary>Selectable runtime models for one environment.</summary>
public sealed record ModelListResult : ITextGridRenderable
{
    /// <summary>Output-envelope schema version.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>The operation status.</summary>
    public string Status { get; init; } = "models-listed";

    /// <summary>The environment that was read.</summary>
    public required string EnvironmentId { get; init; }

    /// <summary>Only models explicitly available for selection, in service order.</summary>
    public required IReadOnlyList<CopilotModelInfo> Models { get; init; }

    /// <summary>Catalog entries explicitly unavailable and excluded from the listing.</summary>
    public int UnavailableModelCount { get; init; }

    /// <summary>Catalog entries excluded because their availability was unconfirmed.</summary>
    public int UnknownAvailabilityModelCount { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines()
    {
        var lines = new List<string> { $"{Models.Count} selectable model(s) in environment '{EnvironmentId}'." };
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

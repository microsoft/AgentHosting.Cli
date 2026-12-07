namespace Microsoft.Agents.Hosting.Cli.Core.Ports;

/// <summary>Reads the runtime model catalog for CLI-authored Copilot Studio agents.</summary>
public interface IModelCatalogPort
{
    /// <summary>Reads the environment's current catalog, including unavailable entries.</summary>
    Task<IReadOnlyList<CopilotModelInfo>> ListModelsAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken);
}

/// <summary>Runtime model metadata, without inferring availability or default selections.</summary>
public sealed record CopilotModelInfo
{
    /// <summary>The canonical model identifier.</summary>
    public required string ModelSeries { get; init; }

    /// <summary>The display label, falling back to the identifier.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The provider, when reported.</summary>
    public string? Provider { get; init; }

    /// <summary>The model description, when reported.</summary>
    public string? Description { get; init; }

    /// <summary>The authoritative selection verdict; null means unconfirmed.</summary>
    public bool? IsAvailableForSelection { get; init; }

    /// <summary>Whether this is the runtime default; null means unreported.</summary>
    public bool? IsDefault { get; init; }

    /// <summary>Whether this is the new-agent default, independently of the runtime default.</summary>
    public bool? IsDefaultNewAgent { get; init; }

    /// <summary>Whether platform policy locks the selection.</summary>
    public bool? IsOverriddenSelection { get; init; }

    /// <summary>The lifecycle label, when reported.</summary>
    public string? PublicStatus { get; init; }

    /// <summary>The reported retirement date; it does not determine availability.</summary>
    public string? RetirementDate { get; init; }

    /// <summary>Whether the runtime requires a data-retention notice; null means unknown.</summary>
    public bool? RequiresDataRetention { get; init; }
}

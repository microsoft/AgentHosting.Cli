namespace Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;

/// <summary>Deletes custom connectors from an environment by id, and nothing else.</summary>
public interface ICustomConnectorDeleter
{
    /// <summary>Deletes a custom connector from an environment, counting one already gone as deleted, and returns why the delete failed, or null.</summary>
    /// <param name="environmentId">The environment holding the connector.</param>
    /// <param name="connectorId">The connector to delete.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    Task<string?> DeleteConnectorAsync(string environmentId, string connectorId, CancellationToken cancellationToken);
}

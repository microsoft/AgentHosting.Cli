namespace Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;

public sealed partial class Cleanup
{
    private async Task<string?> RemoveFixtureConnectorAsync(Ledger ledger, LedgerEntry entry, CancellationToken cancellationToken)
    {
        if (ledger.Entries.FirstOrDefault(agent => agent.Kind == ResourceKind.McsAgent && agent.State != ResourceState.Deleted && string.Equals(agent.Cleanup.SchemaName, entry.Cleanup.SchemaName, StringComparison.OrdinalIgnoreCase)) is { } survivor)
        {
            return $"kept for a later cleanup: fixture agent {survivor.Cleanup.SchemaName} was not deleted and may still use it";
        }

        return entry.Cleanup.EnvironmentId is { Length: > 0 } environmentId && entry.Cleanup.ConnectorId is { Length: > 0 } connectorId
            ? await _connectors.DeleteConnectorAsync(environmentId, connectorId, cancellationToken).ConfigureAwait(false)
            : "the ledger entry has no environment or connector id";
    }
}

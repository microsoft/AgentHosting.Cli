using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.CopilotStudio.McsCore;

namespace Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;

public sealed partial class Cleanup
{
    /// <summary>Writes a carrier project into a directory that names only the given custom connectors, and returns the display name its record must carry.</summary>
    /// <param name="directory">The empty directory the carrier is written into.</param>
    /// <param name="connectorIds">The custom connectors the carrier names.</param>
    /// <returns>The carrier's display name.</returns>
    public static string WriteConnectorCarrier(string directory, IReadOnlyList<string> connectorIds)
    {
        var marker = Guid.NewGuid().ToString("N")[..6];
        var name = $"ahe2e connector carrier {marker}";

        File.WriteAllText(Path.Combine(directory, AgentConfigLocator.ProjectSettingsFileName), $"displayName: {name}\nschemaName: ahe2e_carrier{marker}\n");

        foreach (var connectorId in connectorIds)
        {
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(directory, CustomConnectorLayout.FolderName, $"carrier-{connectorId}")).FullName, CustomConnectorLayout.MetadataFileName), $"{{\"connectorid\":\"{connectorId}\"}}");
        }

        return name;
    }

    private async Task RemoveFixtureConnectorsAsync(Ledger ledger, CancellationToken cancellationToken)
    {
        foreach (var environment in ledger.Outstanding.Where(entry => entry.Kind == ResourceKind.McsFixtureConnector).GroupBy(entry => entry.Cleanup.EnvironmentId ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            _transcript.Note($"cleanup {environment.Count()} fixture custom connector(s) in {environment.Key} through a carrier project");
            string? failure;

            try
            {
                failure = await DeleteThroughConnectorCarrierAsync(environment.Key, [.. environment.Select(entry => entry.Cleanup.ConnectorId ?? string.Empty)], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure = exception.Message;
            }

            foreach (var entry in environment)
            {
                if (failure is null)
                {
                    ledger.MarkDeleted(entry.Id);
                }
                else
                {
                    ledger.MarkOrphaned(entry.Id, failure);
                }
            }
        }
    }

    private async Task<string?> DeleteThroughConnectorCarrierAsync(string environmentId, IReadOnlyList<string> connectorIds, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("ahe2e-connector-carrier-").FullName;

        try
        {
            var name = WriteConnectorCarrier(directory, connectorIds);
            var carrier = await RegisterCarrierAsync(directory, AgentTypes.McsAgent, name, environmentId, cancellationToken).ConfigureAwait(false);

            if (carrier.Failure is { } failure)
            {
                return failure;
            }

            var deleted = await _msagent.RunAsync(["agent", "delete", "--agent-id", carrier.AgentId, "--deployment-name", carrier.DeploymentName, "--all-resources"], directory, name, TimeSpan.FromMinutes(10), cancellationToken: cancellationToken).ConfigureAwait(false);

            return deleted.ExitCode == 0 ? null : $"agent delete --all-resources through the connector carrier exited {deleted.ExitCode}: {Summarize(deleted)}";
        }
        finally
        {
            FileTree.TryDeleteDirectory(directory);
        }
    }
}

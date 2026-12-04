using Microsoft.Agents.Platform.Content.Abstractions;
using Microsoft.CopilotStudio.Sync;
using Microsoft.CopilotStudio.Sync.Dataverse;

namespace Microsoft.Agents.Hosting.Cli.CopilotStudio;

internal sealed class AgentHostSyncDataverseClient(IDataverseHttpClientAccessor httpClientAccessor, string userAgent) : SyncDataverseClient(httpClientAccessor, userAgent)
{
    internal const string UnprotectedConnectorUpdateRefusal = "Copilot Studio can't refuse a connector update made from an outdated copy, so msagent updates an existing custom connector only with --overwrite. Deploy again with --overwrite to replace the cloud copy.";

    /// <summary>Saves a custom connector, refusing to update an existing one unless the push may overwrite the cloud copy.</summary>
    public override Task<CustomConnectorMetadata> SaveConnectorAsync(CustomConnectorMetadata connector, bool exists, long? expectedVersion, CancellationToken cancellationToken) => exists && expectedVersion is not null ? Task.FromException<CustomConnectorMetadata>(new InvalidOperationException(UnprotectedConnectorUpdateRefusal)) : base.SaveConnectorAsync(connector, exists, expectedVersion, cancellationToken);
}

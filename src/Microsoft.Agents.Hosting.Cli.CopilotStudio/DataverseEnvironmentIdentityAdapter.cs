using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.CopilotStudio;

/// <summary>Verifies environment correspondence using the target organization's own identity.</summary>
public sealed class DataverseEnvironmentIdentityAdapter(DataverseWebApiClient client) : ICopilotEnvironmentIdentityPort
{
    private readonly DataverseWebApiClient _client = client ?? throw new ArgumentNullException(nameof(client));

    /// <inheritdoc />
    public async Task VerifyAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        using var document = await ReadIdentityAsync(environment, cancellationToken).ConfigureAwait(false);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("Detail", out var detail) || detail.ValueKind != JsonValueKind.Object
            || DataverseWebApiClient.ReadString(detail, "EnvironmentId") is not { Length: > 0 } environmentId
            || DataverseWebApiClient.ReadString(detail, "TenantId") is not { Length: > 0 } tenantId)
            throw CopilotStudioException.ServiceError("Dataverse organization identity verification",
                "The organization did not return usable environment and tenant identity.");

        if (!string.Equals(PowerPlatformApiDiscovery.NormalizeEnvironmentId(environmentId),
                PowerPlatformApiDiscovery.NormalizeEnvironmentId(environment.EnvironmentId), StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(tenantId, out var actualTenant)
            || !Guid.TryParse(environment.TenantId, out var expectedTenant) || actualTenant != expectedTenant)
            throw new EndpointTrustException("The Dataverse organization's environment or tenant identity does not match the captured destination. No changes were sent.");
    }

    private async Task<JsonDocument?> ReadIdentityAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.SendAsync(environment, HttpMethod.Get,
                "api/data/v9.2/RetrieveCurrentOrganization(AccessType=@p1)?@p1=Microsoft.Dynamics.CRM.EndpointAccessType'Default'",
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw CopilotStudioException.ServiceError("Dataverse organization identity verification",
                "The organization did not return valid identity JSON.");
        }
    }
}

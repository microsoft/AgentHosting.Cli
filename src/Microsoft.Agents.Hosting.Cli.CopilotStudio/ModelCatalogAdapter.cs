using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Http;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.CopilotStudio;

/// <summary>Reads the runtime model catalog directly through the discovered Bot Management gateway.</summary>
public sealed class ModelCatalogAdapter : IModelCatalogPort, IDisposable
{
    private const string Operation = "list runtime models";
    private readonly HttpClient _http;
    private readonly ITokenProvider _tokens;
    private readonly PowerPlatformApiTargetConfig _target;
    private readonly IProfileCredentialProvider? _credentials;

    /// <summary>Creates an adapter owning its HTTP client; acquisition stays silent and profile-bound.</summary>
    public ModelCatalogAdapter(HttpClient http, ITokenProvider tokens, PowerPlatformApiTargetConfig target,
        IProfileCredentialProvider? credentials = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _credentials = credentials;
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <inheritdoc />
    public async Task<IReadOnlyList<CopilotModelInfo>> ListModelsAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        cancellationToken.ThrowIfCancellationRequested();
        CapturedSyncTokenProvider.RequireUser(environment);
        var advertised = environment.AgentManagementUrl
            ?? throw CopilotStudioException.AgentManagementEndpointMissing(environment.EnvironmentId);
        var gateway = CapturedSyncTokenProvider.CloudMap(environment, PowerPlatformCloudMap.ForTarget(_target))
            .RequireTrustedAgentManagementGateway(advertised, "runtime model catalog");
        var target = environment.Context?.Target ?? _target;
        var scope = AgentHostSyncAuthProvider.IslandAudienceFor(PowerAppsServiceTarget.ClusterFor(target)).OriginalString + "/user_impersonation";
        var tokens = CapturedSyncTokenProvider.For(_tokens, _credentials, environment.Context);
        var token = AcquiredTokenTenant.Require(
            await tokens.AcquireTokenSilentAsync([scope], environment.TenantId, cancellationToken).ConfigureAwait(false),
            environment.TenantId);
        var endpoint = new Uri(gateway.AbsoluteUri.TrimEnd('/') +
            $"/api/botmanagement/v1/environments/{Uri.EscapeDataString(environment.EnvironmentId)}/featureSettings/modelSettings/cli");
        var clientRequestId = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("X-CCI-TenantId", environment.TenantId);
        request.Headers.Add(ServiceCorrelation.ClientRequestIdHeader, clientRequestId);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = $"HTTP {(int)response.StatusCode}.";
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                detail += " The runtime catalog is unavailable; this environment may not be onboarded. No alternate catalog was used.";
            }
            throw CopilotStudioException.ServiceError(Operation,
                new ServiceCorrelation(clientRequestId, ServiceCorrelation.ReadServiceRequestId(response)).Annotate(detail));
        }

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException();
            }
            return document.RootElement.EnumerateArray().Select(ReadModel).ToArray();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw CopilotStudioException.ServiceError(Operation, "The service did not return a readable runtime model catalog.");
        }
    }

    private static CopilotModelInfo ReadModel(JsonElement row)
    {
        var series = String(row, "modelSeries");
        if (string.IsNullOrWhiteSpace(series))
        {
            throw new JsonException();
        }
        bool? available = null;
        if (row.TryGetProperty("availability", out var availability) && availability.ValueKind != JsonValueKind.Null)
        {
            available = Boolean(availability, "isAvailableForSelection");
        }
        return new CopilotModelInfo
        {
            ModelSeries = series,
            DisplayName = String(row, "modelDisplayName") ?? String(row, "displayName") ?? series,
            Provider = String(row, "provider"),
            Description = String(row, "modelDescription"),
            IsAvailableForSelection = available,
            IsDefault = Boolean(row, "isDefault"),
            IsDefaultNewAgent = Boolean(row, "isDefaultNewAgent"),
            IsOverriddenSelection = Boolean(row, "isOverriddenSelection"),
            PublicStatus = String(row, "publicStatus"),
            RetirementDate = String(row, "retirementDate"),
            RequiresDataRetention = Boolean(row, "requiresDataRetention"),
        };
    }

    private static string? String(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;

    private static bool? Boolean(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetBoolean() : null;
}

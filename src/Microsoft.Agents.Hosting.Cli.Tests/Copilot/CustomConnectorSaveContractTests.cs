using System.Net;
using System.Text;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.CopilotStudio.Sync;
using Microsoft.CopilotStudio.Sync.Dataverse;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class CustomConnectorSaveContractTests : IDisposable
{
    private const string Organization = "https://contoso.crm.dynamics.com/";

    private const long StoredVersion = 7;

    private static readonly Guid ConnectorId = Guid.Parse("6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b");

    private readonly CapturingPackageHandler _handler;

    private readonly AgentHostDataverseHttpClientAccessor _accessor;

    private readonly SyncDataverseClient _client;

    private long _cloudVersion = StoredVersion;

    public CustomConnectorSaveContractTests()
    {
        _handler = new(Respond);
        _accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => _handler);
        _accessor.SetDataverseOrganization(new Uri(Organization));
        _client = new SyncDataverseClient(_accessor, "tests");
        _client.SetDataverseUrl(Organization);
    }

    public void Dispose() => _accessor.Dispose();

    private static CustomConnectorMetadata ConnectorWithIcon() => new() { ConnectorId = ConnectorId, Name = "cr_weather", OpenApiDefinition = "{\"swagger\":\"2.0\"}", IconBlobBase64 = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]) };

    private static HttpResponseMessage Json(HttpStatusCode status, string payload) => new(status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private HttpResponseMessage Respond(HttpRequestMessage request) => request.Method == HttpMethod.Get
        ? Json(HttpStatusCode.OK, $"{{\"value\":[{{\"connectorid\":\"{ConnectorId}\",\"versionnumber\":{_cloudVersion}}}]}}")
        : request.Headers.TryGetValues("If-Match", out var conditions) && conditions.Single() != "*"
            ? Json(HttpStatusCode.BadRequest, "{\"error\":{\"code\":\"0x8006088d\",\"message\":\"Optimistic concurrency isn't enabled for entity type ImageDescriptor.\"}}")
            : Json(HttpStatusCode.OK, $"{{\"connectorid\":\"{ConnectorId}\",\"versionnumber\":{_cloudVersion + 1}}}");

    [Fact]
    public async Task UpdatingAConnectorThePushMayOverwrite_SavesItWithoutAVersionCondition()
    {
        var stored = await _client.SaveConnectorAsync(ConnectorWithIcon(), exists: true, expectedVersion: null, CancellationToken.None);

        Assert.Equal(StoredVersion + 1, stored.VersionNumber);
        var update = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Patch, update.Method);
        Assert.Equal("*", update.IfMatch);
    }

    [Fact]
    public async Task UpdatingAConnectorWhoseCloudVersionIsUnchanged_ChecksTheVersionAndThenSavesIt()
    {
        var stored = await _client.SaveConnectorAsync(ConnectorWithIcon(), exists: true, expectedVersion: StoredVersion, CancellationToken.None);

        Assert.Equal(StoredVersion + 1, stored.VersionNumber);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Patch }, _handler.Requests.Select(request => request.Method));
        Assert.Equal("*", _handler.Requests[1].IfMatch);
    }

    [Fact]
    public async Task UpdatingAConnectorThatChangedInTheCloud_IsRefusedBeforeAnyWrite()
    {
        _cloudVersion = StoredVersion + 1;

        var failure = await Assert.ThrowsAsync<DataverseRequestException>(() => _client.SaveConnectorAsync(ConnectorWithIcon(), exists: true, expectedVersion: StoredVersion, CancellationToken.None));

        Assert.Equal(HttpStatusCode.PreconditionFailed, failure.StatusCode);
        Assert.Equal(HttpMethod.Get, Assert.Single(_handler.Requests).Method);
    }

    [Fact]
    public async Task CreatingAConnector_IsSentEvenWithAnExpectedVersion()
    {
        var stored = await _client.SaveConnectorAsync(ConnectorWithIcon(), exists: false, expectedVersion: StoredVersion, CancellationToken.None);

        Assert.Equal(StoredVersion + 1, stored.VersionNumber);
        var create = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Null(create.IfMatch);
    }
}

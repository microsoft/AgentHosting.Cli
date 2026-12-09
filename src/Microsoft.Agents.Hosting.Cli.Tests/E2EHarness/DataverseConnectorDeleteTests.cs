using System.Net;
using Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;

namespace Microsoft.Agents.Hosting.Cli.Tests.E2EHarness;

public sealed class DataverseConnectorDeleteTests
{
    private const string ConnectorId = "1c1c1c1c-0000-4000-8000-000000000001";

    [Fact]
    public void ConnectorUri_AddressesTheConnectorRowOfTheInstance() =>
        Assert.Equal(new Uri($"https://org.example.test/api/data/v9.2/connectors({ConnectorId})"), DataverseProbe.ConnectorUri(new Uri("https://org.example.test/"), ConnectorId.ToUpperInvariant()));

    [Theory]
    [InlineData("1c1c1c1c-0000-4000-8000-000000000001)/bots(2c2c2c2c-0000-4000-8000-000000000002")]
    [InlineData("1c1c1c1c")]
    [InlineData("")]
    public void ConnectorUri_RefusesAnIdThatIsNotAGuid(string connectorId) =>
        Assert.Throws<E2EException>(() => DataverseProbe.ConnectorUri(new Uri("https://org.example.test/"), connectorId));

    [Theory]
    [InlineData(HttpStatusCode.NoContent, null)]
    [InlineData(HttpStatusCode.NotFound, null)]
    [InlineData(HttpStatusCode.Conflict, $"Dataverse refused to delete custom connector {ConnectorId}: 409 the connector is in use")]
    public void DeleteFailure_CountsAConnectorAlreadyGoneAsDeletedAndReportsAnyOtherRefusal(HttpStatusCode status, string? failure) =>
        Assert.Equal(failure, DataverseProbe.DeleteFailure(ConnectorId, new OracleResponse(status, "the connector is in use")));

    [Theory]
    [InlineData($"https://org.example.test/api/data/v9.2/bots({ConnectorId})")]
    [InlineData($"https://org.example.test/api/data/v9.2/connectors({ConnectorId})/connectionreferences")]
    [InlineData($"https://org.example.test/api/data/v9.2/connectors({ConnectorId})?$select=name")]
    [InlineData($"http://org.example.test/api/data/v9.2/connectors({ConnectorId})")]
    [InlineData($"https://org.example.test/api/data/v9.1/connectors({ConnectorId})")]
    [InlineData($"https://org.example.test/api/data/v9.2/connectors({ConnectorId}x")]
    [InlineData("https://org.example.test/api/data/v9.2/connectors(connector)")]
    public async Task DeleteConnector_RefusesAnyAddressButOneCustomConnectorRow(string address) =>
        await Assert.ThrowsAsync<E2EException>(() => OracleHttp.DeleteConnectorAsync(new Uri(address), "token", null, CancellationToken.None));
}

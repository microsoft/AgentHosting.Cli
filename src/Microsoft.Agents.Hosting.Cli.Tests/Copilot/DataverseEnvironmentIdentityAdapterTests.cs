using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class DataverseEnvironmentIdentityAdapterTests
{
    private const string EnvironmentId = "11111111-2222-3333-4444-555555555555";
    private const string TenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private static CopilotEnvironmentContext Target(string environmentId = EnvironmentId) => new()
    {
        EnvironmentId = environmentId,
        TenantId = TenantId,
        DataverseOrganization = new Uri("https://contoso.crm.dynamics.com/"),
    };

    private static string Identity(string environmentId = EnvironmentId, string tenantId = TenantId) =>
        JsonSerializer.Serialize(new { Detail = new { EnvironmentId = environmentId, TenantId = tenantId } });

    [Theory]
    [InlineData(EnvironmentId)]
    [InlineData("/providers/Microsoft.PowerApps/environments/" + EnvironmentId)]
    [InlineData("Default-" + EnvironmentId)]
    public async Task MatchingIdentityUsesOneAuthenticatedDataverseRead(string id)
    {
        var target = Target(id);
        using var handler = new Handler(Identity(id[(id.LastIndexOf('/') + 1)..]));
        using var accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => handler);
        var adapter = new DataverseEnvironmentIdentityAdapter(new DataverseWebApiClient(new StubSolutionVersionsClient(), accessor));

        await adapter.VerifyAsync(target, default);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(target.DataverseOrganization.Host, request.Uri.Host);
        Assert.Contains("RetrieveCurrentOrganization", request.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("Bearer", request.Authentication);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{not-json")]
    [InlineData("[]")]
    [InlineData("{\"Detail\":null}")]
    [InlineData("{\"Detail\":{\"EnvironmentId\":42,\"TenantId\":true}}")]
    [InlineData("{\"Detail\":{\"EnvironmentId\":\"\",\"TenantId\":\"\"}}")]
    public async Task MissingOrMalformedIdentityIsNotAValidMapping(string body)
    {
        using var handler = new Handler(body);
        using var accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => handler);
        var adapter = new DataverseEnvironmentIdentityAdapter(new DataverseWebApiClient(new StubSolutionVersionsClient(), accessor));

        await Assert.ThrowsAsync<CopilotStudioException>(() => adapter.VerifyAsync(Target(), default));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("99999999-2222-3333-4444-555555555555", TenantId)]
    [InlineData(EnvironmentId, "99999999-bbbb-cccc-dddd-eeeeeeeeeeee")]
    public async Task ConflictingOrganizationIdentityIsRejected(string environmentId, string tenantId)
    {
        using var handler = new Handler(Identity(environmentId, tenantId));
        using var accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => handler);
        var adapter = new DataverseEnvironmentIdentityAdapter(new DataverseWebApiClient(new StubSolutionVersionsClient(), accessor));

        await Assert.ThrowsAsync<EndpointTrustException>(() => adapter.VerifyAsync(Target(), default));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task UnavailableIdentityFailsExplicitly(HttpStatusCode status)
    {
        using var handler = new Handler("{}", status);
        using var accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => handler);
        var adapter = new DataverseEnvironmentIdentityAdapter(new DataverseWebApiClient(new StubSolutionVersionsClient(), accessor));

        var failure = await Assert.ThrowsAnyAsync<AgentHostingException>(() => adapter.VerifyAsync(Target(), default));
        Assert.IsType(status == HttpStatusCode.Redirect ? typeof(EndpointTrustException) : typeof(CopilotStudioException), failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CancellationDoesNotIssueAnIdentityRequest()
    {
        using var handler = new Handler(Identity());
        using var accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => handler);
        var adapter = new DataverseEnvironmentIdentityAdapter(new DataverseWebApiClient(new StubSolutionVersionsClient(), accessor));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.VerifyAsync(Target(), cancellation.Token));

        Assert.Empty(handler.Requests);
    }

    private sealed class Handler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Authentication)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.Scheme));
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}

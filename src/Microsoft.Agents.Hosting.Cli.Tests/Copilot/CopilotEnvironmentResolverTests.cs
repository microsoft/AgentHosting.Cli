using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class CopilotEnvironmentResolverTests
{
    private static (CopilotEnvironmentResolver Resolver, FakeEnvironmentClient Client) Create(params PowerPlatformEnvironment[] environments)
    {
        var client = new FakeEnvironmentClient(environments);
        var service = EnvironmentFixtures.Service(client, new InMemoryEnvironmentSelectionStore(), InMemoryAuthProfileStore.SignedIn("op@contoso.com", EnvironmentFixtures.ContosoTenant));

        return (new CopilotEnvironmentResolver(service, PowerPlatformCloudMap.ForCloud(CloudInstance.Public)), client);
    }

    [Fact]
    public async Task WriteVerificationIsReusedOnlyWithinTheReturnedTarget()
    {
        var client = new FakeEnvironmentClient();
        var selection = EnvironmentFixtures.Service(client, new InMemoryEnvironmentSelectionStore(),
            InMemoryAuthProfileStore.SignedIn("op@contoso.com", EnvironmentFixtures.ContosoTenant));
        var identity = new RecordingIdentity();
        var resolver = new CopilotEnvironmentResolver(selection, PowerPlatformCloudMap.ForCloud(CloudInstance.Public), identity);
        var target = new CopilotEnvironmentContext
        {
            EnvironmentId = "env-1",
            TenantId = EnvironmentFixtures.ContosoTenant,
            DataverseOrganization = new Uri(CopilotTestFixtures.DataverseOrganization),
        };

        var verified = await resolver.VerifyForWriteAsync(target, default);
        Assert.Same(verified, await resolver.VerifyForWriteAsync(verified, default));
        Assert.False(target.DataverseIdentityVerified);
        Assert.True(verified.DataverseIdentityVerified);
        Assert.Equal(1, identity.Calls);
        Assert.Equal(0, client.ListCalls);
    }

    [Fact]
    public async Task MissingVerifierCannotAuthorizeUnverifiedCoordinates()
    {
        var (resolver, _) = Create();
        var target = new CopilotEnvironmentContext
        {
            EnvironmentId = "env-1",
            TenantId = EnvironmentFixtures.ContosoTenant,
            DataverseOrganization = new Uri(CopilotTestFixtures.DataverseOrganization),
        };

        await Assert.ThrowsAsync<AuthenticationContextException>(() => resolver.VerifyForWriteAsync(target, default));
    }

    private sealed class RecordingIdentity : ICopilotEnvironmentIdentityPort
    {
        public int Calls { get; private set; }

        public Task VerifyAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Resolve_KnownUserIdDiscoversOnlyWhenDataverseCoordinatesAreMissing()
    {
        const string id = "11111111-2222-3333-4444-555555555555";
        var (resolver, client) = Create(EnvironmentFixtures.Environment(id, instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var resolved = await resolver.ResolveAsync(id, default);

        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), resolved.DataverseOrganization);
        Assert.Equal(1, client.ListCalls);
    }

    [Fact]
    public async Task List_ReadsTheInventoryOnceForEveryEnvironment()
    {
        var (resolver, client) = Create(
            EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-2", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-3", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Equal(3, inventory.Reachable.Count);
        Assert.Equal(1, client.ListCalls);
    }

    [Fact]
    public async Task List_OrdersTheInventoryByEnvironmentId()
    {
        var (resolver, _) = Create(
            EnvironmentFixtures.Environment("env-c", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-a", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-b", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Equal(["env-a", "env-b", "env-c"], inventory.Reachable.Select(environment => environment.EnvironmentId));
    }

    [Fact]
    public async Task List_CarriesTheDataverseOrganizationFromTheListing()
    {
        var (resolver, _) = Create(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), Assert.Single(inventory.Reachable).DataverseOrganization);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("http://contoso.crm.dynamics.com/")]
    [InlineData("https://user:secret@contoso.crm.dynamics.com/")]
    [InlineData("https://contoso.crm.dynamics.com:8443/")]
    public async Task List_ReportsAnEnvironmentWithoutAUsableOrganizationUrlAsUnreachable(string? instanceUrl)
    {
        var (resolver, _) = Create(
            EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-2", instanceUrl: instanceUrl));

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Equal("env-1", Assert.Single(inventory.Reachable).EnvironmentId);
        Assert.Equal("env-2", Assert.Single(inventory.Unreachable));
    }

    [Fact]
    public async Task List_WithNoEnvironments_ReportsAnEmptyInventory()
    {
        var (resolver, _) = Create();

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Empty(inventory.Reachable);
        Assert.Empty(inventory.Unreachable);
    }

    [Fact]
    public async Task Resolve_ForAnEnvironmentWithoutAnOrganizationUrl_Fails()
    {
        var (resolver, _) = Create(EnvironmentFixtures.Environment("env-1", instanceUrl: null));

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(
            () => resolver.ResolveAsync("env-1", CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.EnvironmentMissingInstanceUrl, failure.ErrorKind);
    }

    [Theory]
    [InlineData("https://evil.example.com/")]
    [InlineData("https://contoso.crm.dynamics.com.attacker.example/")]
    [InlineData("https://contoso.crm.dynamics.cn/")]
    public async Task List_ReportsAnEnvironmentOutsideTheCloudsDataverseHostsAsUnreachable(string instanceUrl)
    {
        var (resolver, _) = Create(
            EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-2", instanceUrl: instanceUrl));

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Equal("env-1", Assert.Single(inventory.Reachable).EnvironmentId);
        Assert.Equal("env-2", Assert.Single(inventory.Unreachable));
    }

    [Theory]
    [InlineData("https://contoso.crm4.dynamics.com/")]
    [InlineData("https://org-with-dashes.crm16.dynamics.com/")]
    public async Task List_ReportsARegionalCommercialOrganizationAsReachable(string instanceUrl)
    {
        var (resolver, _) = Create(EnvironmentFixtures.Environment("env-1", instanceUrl: instanceUrl));

        var inventory = await resolver.ListAsync(CancellationToken.None);

        Assert.Equal(new Uri(instanceUrl), Assert.Single(inventory.Reachable).DataverseOrganization);
        Assert.Empty(inventory.Unreachable);
    }

    [Fact]
    public async Task Resolve_ForAnEnvironmentOutsideTheCloudsDataverseHosts_FailsWithoutMintingAToken()
    {
        var (resolver, _) = Create(EnvironmentFixtures.Environment("env-1", instanceUrl: "https://evil.example.com/"));

        var failure = await Assert.ThrowsAsync<EndpointTrustException>(
            () => resolver.ResolveAsync("env-1", CancellationToken.None));

        Assert.Contains("evil.example.com", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resolve_ForATrustedEnvironment_CarriesTheOrganizationUrl()
    {
        var (resolver, _) = Create(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var context = await resolver.ResolveAsync("env-1", CancellationToken.None);

        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), context.DataverseOrganization);
    }

    [Fact]
    public async Task ResolveFromInventory_WithoutAnEnvironment_ReadsTheActiveEnvironmentFromTheInventory()
    {
        var (resolver, client) = ManagedAgentFixtures.StaleSelectionResolver("https://renamed.crm.dynamics.com/", EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var context = await resolver.ResolveFromInventoryAsync(null, CancellationToken.None);

        Assert.Equal("env-1", context.EnvironmentId);
        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), context.DataverseOrganization);
        Assert.Equal(1, client.ListCalls);
    }

    [Fact]
    public async Task ResolveFromInventory_WithAnEnvironment_ReadsTheInventoryOnce()
    {
        var (resolver, client) = Create(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var context = await resolver.ResolveFromInventoryAsync("env-1", CancellationToken.None);

        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), context.DataverseOrganization);
        Assert.Equal(1, client.ListCalls);
    }
}

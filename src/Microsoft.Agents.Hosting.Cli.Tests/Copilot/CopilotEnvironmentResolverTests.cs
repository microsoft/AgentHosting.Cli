using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class CopilotEnvironmentResolverTests
{
    private const string KnownEnvironmentId = "11111111-2222-3333-4444-555555555555";

    private static (CopilotEnvironmentResolver Resolver, FakeEnvironmentClient Client) Create(params PowerPlatformEnvironment[] environments)
    {
        var client = new FakeEnvironmentClient(environments);
        var service = EnvironmentFixtures.Service(client, new InMemoryEnvironmentSelectionStore(), InMemoryAuthProfileStore.SignedIn("op@contoso.com", EnvironmentFixtures.ContosoTenant));

        return (new CopilotEnvironmentResolver(service, PowerPlatformCloudMap.ForCloud(CloudInstance.Public)), client);
    }

    private static (CopilotEnvironmentResolver Resolver, FakeEnvironmentClient Client) Advertising(string? gateway, bool selected)
    {
        var environment = CopilotTestFixtures.GatewayEnvironment(KnownEnvironmentId, gateway: gateway);

        return selected ? ManagedAgentFixtures.TrackedResolver(environment) : Create(environment);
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

    [Theory]
    [InlineData("Production")]
    [InlineData(CopilotTestFixtures.DataverseOrganization)]
    public async Task Resolve_LegacySelectorHintsCannotReplaceCanonicalInventoryIdentity(string selector)
    {
        const string id = "11111111-2222-3333-4444-555555555555";
        var (resolver, client) = Create(EnvironmentFixtures.Environment(id,
            instanceUrl: CopilotTestFixtures.DataverseOrganization) with { DisplayName = "Production" });

        var resolved = await resolver.ResolveAsync(selector,
            [new(selector, EnvironmentFixtures.ContosoTenant, CopilotTestFixtures.DataverseOrganization)], default);

        Assert.Equal(id, resolved.EnvironmentId);
        Assert.True(resolved.DataverseIdentityVerified);
        Assert.Equal(1, client.ListCalls);
    }

    [Theory]
    [InlineData("Production", "https://fabrikam.crm.dynamics.com/")]
    [InlineData("https://fabrikam.crm.dynamics.com/", "https://fabrikam.crm.dynamics.com/")]
    [InlineData("Production", null)]
    public async Task Resolve_LegacySelectorRejectsConflictingRecordedOrganization(string selector, string? discoveredOrganization)
    {
        const string id = "11111111-2222-3333-4444-555555555555";
        var (resolver, client) = Create(EnvironmentFixtures.Environment(id,
            instanceUrl: discoveredOrganization) with { DisplayName = "Production" });

        await Assert.ThrowsAsync<EndpointTrustException>(() => resolver.ResolveAsync(selector,
            [new(selector, EnvironmentFixtures.ContosoTenant, CopilotTestFixtures.DataverseOrganization)], default));

        Assert.Equal(1, client.ListCalls);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData(CopilotTestFixtures.DataverseOrganization)]
    public async Task Resolve_LegacySelectorRejectsConflictingRecordedTenant(string selector)
    {
        const string id = "11111111-2222-3333-4444-555555555555";
        var (resolver, client) = Create(EnvironmentFixtures.Environment(id,
            instanceUrl: CopilotTestFixtures.DataverseOrganization) with { DisplayName = "Production" });

        await Assert.ThrowsAsync<EnvironmentTenantMismatchException>(() => resolver.ResolveAsync(selector,
            [new(selector, EnvironmentFixtures.FabrikamTenant, CopilotTestFixtures.DataverseOrganization)], default));

        Assert.Equal(1, client.ListCalls);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData(CopilotTestFixtures.DataverseOrganization)]
    public async Task Resolve_ServicePrincipalCannotUseLegacySelectorHintsToBypassDiscoveryRestriction(string selector)
    {
        var (resolver, _, tokens) = await ProfilePrincipalPreflightTests.ContextAsync(AuthPrincipalType.ServicePrincipal);

        await Assert.ThrowsAsync<UserPrincipalRequiredException>(() => resolver.ResolveAsync(selector,
            [new(selector, EnvironmentFixtures.ContosoTenant, CopilotTestFixtures.DataverseOrganization)], default));

        Assert.Empty(tokens.Resources);
    }

    [Fact]
    public async Task ResolveForContext_ObservesAdditionalTargetWithoutRecapturingTheActiveProfile()
    {
        const string id = "11111111-2222-3333-4444-555555555555";
        var client = new FakeEnvironmentClient();
        var observer = new RecordingEnvironmentObserver();
        var profiles = InMemoryAuthProfileStore.SignedIn("replacement", EnvironmentFixtures.ContosoTenant);
        var selection = EnvironmentFixtures.Service(client, new InMemoryEnvironmentSelectionStore(), profiles, observer);
        var resolver = new CopilotEnvironmentResolver(selection, PowerPlatformCloudMap.ForCloud(CloudInstance.Public));
        var profile = EnvironmentFixtures.Account() with { ProfileId = "captured" };
        var captured = new EnvironmentResolutionContext(profile, PowerPlatformApiTargetConfig.Public);

        var resolved = await resolver.ResolveForContextAsync(captured, id,
            [new(id, EnvironmentFixtures.ContosoTenant, CopilotTestFixtures.DataverseOrganization)], default);

        Assert.Same(profile, resolved.Context?.Profile);
        Assert.Equal(0, client.ListCalls);
        var observed = Assert.Single(observer.Observations);
        Assert.Equal(id, observed.Target.EnvironmentId);
        Assert.Same(profile, observed.Context.Profile);
    }

    private sealed class RecordingEnvironmentObserver : IProfileResolvedEnvironmentObserver
    {
        public List<(ResolvedEnvironmentTarget Target, EnvironmentResolutionContext Context)> Observations { get; } = [];

        public void Observe(ResolvedEnvironmentTarget target) => throw new InvalidOperationException("The captured profile is required.");

        public void Observe(ResolvedEnvironmentTarget target, EnvironmentResolutionContext context) => Observations.Add((target, context));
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

    [Fact]
    public async Task ResolveFromInventory_WithoutAnEnvironment_NeverAdoptsAnotherEnvironmentNamedLikeTheSelectedOne()
    {
        var (resolver, client) = ManagedAgentFixtures.StaleSelectionResolver(CopilotTestFixtures.DataverseOrganization, CopilotTestFixtures.GatewayEnvironment("env-2", "env-1"));

        await Assert.ThrowsAsync<EnvironmentNotFoundException>(() => resolver.ResolveFromInventoryAsync(null, CancellationToken.None));

        Assert.Equal(1, client.ListCalls);
    }

    [Fact]
    public async Task Resolve_NeverAdoptsAnotherEnvironmentNamedLikeTheSelectedOneWhenItsOrganizationIsMissing()
    {
        var (resolver, client) = ManagedAgentFixtures.StaleSelectionResolver(null, CopilotTestFixtures.GatewayEnvironment("env-2", "env-1"));

        await Assert.ThrowsAsync<EnvironmentNotFoundException>(() => resolver.ResolveAsync(null, CancellationToken.None));

        Assert.Equal(1, client.ListCalls);
    }

    [Theory]
    [InlineData(true, KnownEnvironmentId)]
    [InlineData(true, null)]
    [InlineData(false, KnownEnvironmentId)]
    public async Task ResolveWithAgentManagementGateway_CarriesTheAdvertisedGatewayAfterOneInventoryRead(bool selected, string? environmentId)
    {
        var (resolver, client) = Advertising(CopilotTestFixtures.AgentManagementGateway, selected);
        var listedBefore = client.ListCalls;

        var environment = await resolver.ResolveWithAgentManagementGatewayAsync(environmentId, CancellationToken.None);

        Assert.Equal(KnownEnvironmentId, environment.EnvironmentId);
        Assert.Equal(new Uri(CopilotTestFixtures.AgentManagementGateway), environment.AgentManagementUrl);
        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), environment.DataverseOrganization);
        Assert.True(environment.DataverseIdentityVerified);
        Assert.Equal(listedBefore + 1, client.ListCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveWithAgentManagementGateway_FailsAfterOneInventoryReadWhenNoGatewayIsAdvertised(bool selected)
    {
        var (resolver, client) = Advertising(null, selected);
        var listedBefore = client.ListCalls;

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => resolver.ResolveWithAgentManagementGatewayAsync(KnownEnvironmentId, CancellationToken.None));

        Assert.Equal(ErrorCodes.CopilotStudio.AgentManagementEndpointMissing, failure.ErrorCode);
        Assert.Equal(listedBefore + 1, client.ListCalls);
    }

    [Theory]
    [InlineData(true, "env-1")]
    [InlineData(false, "env-1")]
    [InlineData(true, KnownEnvironmentId)]
    [InlineData(false, KnownEnvironmentId)]
    [InlineData(false, null)]
    public async Task ResolveWithAgentManagementGateway_RefusesAServicePrincipalBeforeReadingTheInventoryWhetherOrNotCoordinatesAreRecorded(bool dataverseCoordinates, string? environmentId)
    {
        var inventory = new FakeEnvironmentClient(CopilotTestFixtures.GatewayEnvironment("env-1"));
        var (resolver, _, _) = await ProfilePrincipalPreflightTests.ContextAsync(AuthPrincipalType.ServicePrincipal, inventory: inventory, dataverseCoordinates: dataverseCoordinates);

        var failure = await Assert.ThrowsAsync<UserPrincipalRequiredException>(() => resolver.ResolveWithAgentManagementGatewayAsync(environmentId, CancellationToken.None));

        Assert.Equal(ErrorCodes.Authentication.UserPrincipalRequired, failure.ErrorCode);
        Assert.Equal(0, inventory.ListCalls);
    }

    [Fact]
    public async Task ResolveWithAgentManagementGateway_PrefersTheInventoryOrganizationOverAStaleSelection()
    {
        var (resolver, client) = ManagedAgentFixtures.StaleSelectionResolver("https://renamed.crm.dynamics.com/", CopilotTestFixtures.GatewayEnvironment("env-1"));

        var environment = await resolver.ResolveWithAgentManagementGatewayAsync("env-1", CancellationToken.None);

        Assert.Equal(new Uri(CopilotTestFixtures.DataverseOrganization), environment.DataverseOrganization);
        Assert.Equal(new Uri(CopilotTestFixtures.AgentManagementGateway), environment.AgentManagementUrl);
        Assert.Equal(1, client.ListCalls);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("env-1", null)]
    [InlineData("env-1", "env-1")]
    [InlineData("env-1", "/providers/Microsoft.PowerApps/environments/env-1")]
    [InlineData("env-1 replacement", null)]
    [InlineData("env-1 replacement", "env-1")]
    public async Task ResolveWithAgentManagementGateway_NeverAdoptsAnotherEnvironmentNamedLikeTheSelectedOne(string? otherDisplayName, string? environmentId)
    {
        var (resolver, client) = ManagedAgentFixtures.StaleSelectionResolver(CopilotTestFixtures.DataverseOrganization,
            otherDisplayName is null ? [] : [CopilotTestFixtures.GatewayEnvironment("env-2", otherDisplayName)]);

        await Assert.ThrowsAsync<EnvironmentNotFoundException>(() => resolver.ResolveWithAgentManagementGatewayAsync(environmentId, CancellationToken.None));

        Assert.Equal(1, client.ListCalls);
    }
}

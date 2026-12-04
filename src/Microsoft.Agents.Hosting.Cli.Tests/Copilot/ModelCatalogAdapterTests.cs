using System.Net;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class ModelCatalogAdapterTests
{
    [Fact]
    public async Task MapsTheRuntimeVerdictAliasesAndIndependentNullableDefaults()
    {
        using var transport = new Transport("""
            [
              {"modelSeries":"a","modelDisplayName":"Primary","displayName":"Alias","provider":"Provider",
               "isEnabled":false,"isDefault":false,"isDefaultNewAgent":true,"requiresDataRetention":false,
               "publicStatus":"Retired","retirementDate":"2000-01-01","availability":{"isAvailableForSelection":true}},
              {"modelSeries":"b","displayName":"Compatibility label","isEnabled":true,
               "availability":{"isAvailableForSelection":false}},
              {"modelSeries":"c","isEnabled":true,"isDefault":null,"requiresDataRetention":null,"futureField":42}
            ]
            """);
        var tokens = new Tokens();
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), tokens, PowerPlatformApiTargetConfig.Public);

        var models = await adapter.ListModelsAsync(Environment(), default);

        Assert.Equal(3, models.Count);
        Assert.Equal("Primary", models[0].DisplayName);
        Assert.True(models[0].IsAvailableForSelection);
        Assert.False(models[0].IsDefault);
        Assert.True(models[0].IsDefaultNewAgent);
        Assert.False(models[0].RequiresDataRetention);
        Assert.Equal("Retired", models[0].PublicStatus);
        Assert.Equal("2000-01-01", models[0].RetirementDate);
        Assert.Equal("Compatibility label", models[1].DisplayName);
        Assert.False(models[1].IsAvailableForSelection);
        Assert.Equal("c", models[2].DisplayName);
        Assert.Null(models[2].IsAvailableForSelection);
        Assert.Null(models[2].IsDefault);
        Assert.Null(models[2].IsDefaultNewAgent);
        Assert.Null(models[2].RequiresDataRetention);
        Assert.Equal(["api://96ff4394-9197-43aa-b393-6a41652e21f8/user_impersonation"], tokens.Scopes);
        Assert.Equal([EnvironmentFixtures.ContosoTenant], tokens.Tenants);
        Assert.Equal(HttpMethod.Get, transport.Request?.Method);
        Assert.Equal("https://gateway.island.powerapps.com/api/botmanagement/v1/environments/env-1/featureSettings/modelSettings/cli",
            transport.Request?.RequestUri?.AbsoluteUri);
        Assert.Equal(EnvironmentFixtures.ContosoTenant, Assert.Single(transport.Request!.Headers.GetValues("X-CCI-TenantId")));
        Assert.Equal("Bearer management-token", transport.Request.Headers.Authorization?.ToString());
        Assert.Contains(transport.Request.Headers.Accept, value => value.MediaType == "application/json");
        Assert.Null(transport.Request.Content);
    }

    [Theory]
    [InlineData(PowerPlatformApiRing.Production, "96ff4394-9197-43aa-b393-6a41652e21f8")]
    [InlineData(PowerPlatformApiRing.Test, "a522f059-bb65-47c0-8934-7db6e5286414")]
    [InlineData(PowerPlatformApiRing.Preprod, "a522f059-bb65-47c0-8934-7db6e5286414")]
    public async Task UsesCapturedProfileAndRingInsteadOfLegacyTokens(PowerPlatformApiRing ring, string audience)
    {
        var environment = Captured(ring);
        var credentials = new ProfileSyncResourceTests.Credentials();
        var tokens = new Tokens();
        using var transport = new Transport("[]");
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), tokens, PowerPlatformApiTargetConfig.Public, credentials);

        Assert.Empty(await adapter.ListModelsAsync(environment, default));

        var acquisition = Assert.Single(credentials.Requests);
        Assert.Same(environment.Context!.Profile, acquisition.Profile);
        Assert.Equal(environment.TenantId, acquisition.Tenant);
        Assert.Equal([$"api://{audience}/user_impersonation"], acquisition.Scopes);
        Assert.Empty(tokens.Scopes);
        Assert.Empty(tokens.Resources);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("[{\"modelSeries\":\"  \"}]")]
    [InlineData("[{\"modelSeries\":\"model\",\"availability\":\"yes\"}]")]
    [InlineData("[{\"modelSeries\":\"model\",\"availability\":{\"isAvailableForSelection\":\"true\"}}]")]
    public async Task MalformedCatalogIsAFailureRatherThanAnEmptyList(string payload)
    {
        using var transport = new Transport(payload);
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), new Tokens(), PowerPlatformApiTargetConfig.Public);

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => adapter.ListModelsAsync(Environment(), default));

        Assert.Equal(CopilotErrorKinds.ServiceError, failure.ErrorKind);
        Assert.DoesNotContain("management-token", failure.Message);
        Assert.Equal(1, transport.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ServiceErrorsDoNotFallBackOrExposeResponseBodies(HttpStatusCode status)
    {
        using var transport = new Transport("""{"error":{"message":"private-service-detail"}}""", status);
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), new Tokens(), PowerPlatformApiTargetConfig.Public);

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => adapter.ListModelsAsync(Environment(), default));

        Assert.Contains($"HTTP {(int)status}", failure.Message);
        Assert.DoesNotContain("private-service-detail", failure.Message);
        Assert.DoesNotContain("management-token", failure.Message);
        Assert.Equal(1, transport.Calls);
    }

    [Theory]
    [InlineData("https://gateway.island.powerapps.com.attacker.invalid/")]
    [InlineData("http://gateway.island.powerapps.com/")]
    [InlineData("https://gateway.island.powerapps.com:444/")]
    [InlineData("https://gateway.island.powerapps.com/?query=value")]
    [InlineData("https://gateway.island.powerapps.com/#fragment")]
    public async Task UntrustedGatewayFailsBeforeCredentialAcquisition(string gateway)
    {
        var tokens = new Tokens();
        using var transport = new Transport("[]");
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), tokens, PowerPlatformApiTargetConfig.Public);

        await Assert.ThrowsAsync<EndpointTrustException>(() =>
            adapter.ListModelsAsync(Environment() with { AgentManagementUrl = new Uri(gateway) }, default));

        Assert.Empty(tokens.Scopes);
        Assert.Empty(tokens.Resources);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task MissingGatewayWrongTenantAndApplicationProfilesNeverSendARequest()
    {
        using var transport = new Transport("[]");
        var tokens = new Tokens { AcquiredTenantId = EnvironmentFixtures.FabrikamTenant };
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), tokens, PowerPlatformApiTargetConfig.Public);
        await Assert.ThrowsAsync<CopilotStudioException>(() =>
            adapter.ListModelsAsync(Environment() with { AgentManagementUrl = null }, default));
        Assert.Empty(tokens.Scopes);

        await Assert.ThrowsAsync<TokenClaimException>(() => adapter.ListModelsAsync(Environment(), default));
        var environment = Captured(PowerPlatformApiRing.Production);
        await Assert.ThrowsAsync<TokenClaimException>(() => adapter.ListModelsAsync(environment, default));
        environment = environment with
        {
            Context = environment.Context! with
            {
                Profile = environment.Context.Profile with
                {
                    PrincipalType = AuthPrincipalType.ServicePrincipal,
                    CredentialMethod = AuthCredentialMethod.ClientSecret,
                },
            },
        };
        await Assert.ThrowsAsync<UserPrincipalRequiredException>(() => adapter.ListModelsAsync(environment, default));
        Assert.Single(tokens.Scopes);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task PreCanceledReadDoesNotAcquireCredentials()
    {
        var tokens = new Tokens();
        using var transport = new Transport("[]");
        using var adapter = new ModelCatalogAdapter(new HttpClient(transport), tokens, PowerPlatformApiTargetConfig.Public);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.ListModelsAsync(Environment(), cancellation.Token));

        Assert.Empty(tokens.Scopes);
        Assert.Equal(0, transport.Calls);
    }

    private static CopilotEnvironmentContext Environment() => new()
    {
        EnvironmentId = "env-1",
        TenantId = EnvironmentFixtures.ContosoTenant,
        DataverseOrganization = new Uri("https://org.crm.dynamics.com/"),
        AgentManagementUrl = new Uri("https://gateway.island.powerapps.com/"),
    };

    private static CopilotEnvironmentContext Captured(PowerPlatformApiRing ring) => Environment() with
    {
        Context = new(new AuthProfile
        {
            ProfileId = "captured",
            AccountKey = "home",
            Username = "op@contoso.com",
            TenantId = EnvironmentFixtures.ContosoTenant,
            ClientId = AgentHostClientAppConfiguration.DefaultClientId.ToString(),
            CredentialMethod = AuthCredentialMethod.Browser,
            Ring = ring,
        }, PowerPlatformApiTargetSelection.TargetFor(CloudInstance.Public, ring)),
    };

    private sealed class Tokens : ITokenProvider
    {
        public List<string> Resources { get; } = [];
        public List<string> Scopes { get; } = [];
        public List<string?> Tenants { get; } = [];
        public string? AcquiredTenantId { get; init; }

        public Task<TokenAcquisitionResult> AcquireTokenSilentAsync(string resource, string? targetTenantId, CancellationToken cancellationToken)
        {
            Resources.Add(resource);
            return Result(targetTenantId);
        }

        public Task<TokenAcquisitionResult> AcquireTokenSilentAsync(IReadOnlyList<string> scopes, string? targetTenantId, CancellationToken cancellationToken)
        {
            Scopes.AddRange(scopes);
            return Result(targetTenantId);
        }

        private Task<TokenAcquisitionResult> Result(string? tenant)
        {
            Tenants.Add(tenant);
            return Task.FromResult(new TokenAcquisitionResult
            {
                AccessToken = "management-token",
                TenantId = AcquiredTenantId ?? tenant,
            });
        }
    }

    private sealed class Transport(string payload, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(payload) });
        }
    }
}

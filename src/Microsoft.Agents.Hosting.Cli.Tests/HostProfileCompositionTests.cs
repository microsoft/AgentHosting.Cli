using Microsoft.Agents.Hosting.Cli.Auth;
using Microsoft.Agents.Hosting.Cli.Auth.OwnedStorage;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Agents.Hosting.Cli.Telemetry;
using System.Net;
using System.Text;
using System.Text.Json;
using System.CommandLine;
using Azure.Core;
using Microsoft.Agents.Hosting.Cli.Commands.Common;
using Microsoft.Agents.Hosting.Cli.Commands.Features;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class HostProfileCompositionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), ".host-profile-test-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private IServiceCollection Configure(bool interactive, Func<string, string?>? environment = null, string? configDirectory = null,
        PowerPlatformApiTargetConfig? target = null)
    {
        var services = new ServiceCollection().AddSingleton<IClock>(new FixedClock(DateTimeOffset.UnixEpoch)).AddSingleton<IStandardInput>(new FakeStandardInput());
        Program.ConfigureProfileAuthentication(services, new AgentHostAuthOptions { ConfigDirectory = configDirectory ?? _directory, InteractionAllowed = interactive,
            Cloud = target?.Cloud ?? CloudInstance.Public },
            target ?? PowerPlatformApiTargetConfig.Public, environment ?? (_ => null),
            () => throw new InvalidOperationException("Native construction is forbidden."),
            () => throw new InvalidOperationException("Legacy construction is forbidden."));
        services.AddSingleton(sp => AgentCreateFixtures.PendingService(sp.GetRequiredService<EnvironmentSelectionService>()));
        services.AddSingleton(sp => AgentDeployFixtures.PendingUploadService(sp.GetRequiredService<EnvironmentSelectionService>()));
        services.AddSingleton(sp => AgentDeployFixtures.PendingService(sp.GetRequiredService<EnvironmentSelectionService>()));
        services.AddSingleton<Core.Deployments.IDeploymentStore>(new InMemoryDeploymentRecordStore());
        return services;
    }

    [Theory]
    [InlineData(CloudInstance.UsNat, "--help")]
    [InlineData(CloudInstance.UsSec, "--help")]
    [InlineData(CloudInstance.UsNat, "--version")]
    [InlineData(CloudInstance.UsSec, "--version")]
    [InlineData(CloudInstance.UsNat, "clear")]
    [InlineData(CloudInstance.UsSec, "clear")]
    [InlineData(CloudInstance.UsNat, "list")]
    [InlineData(CloudInstance.UsSec, "list")]
    public async Task NationalProfileBootstrapAndNonStudioHostActivationRemainUsable(CloudInstance cloud, string verb)
    {
        Directory.CreateDirectory(_directory);
        var store = new Core.Auth.FileAuthProfileStore(Path.Combine(_directory, "auth-profiles-csharp.json"));
        await store.UpsertAsync(new AuthProfile
        {
            AccountKey = "principal", Username = "", Cloud = cloud, TenantId = EnvironmentFixtures.ContosoTenant,
            ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
            PrincipalType = AuthPrincipalType.ServicePrincipal, CredentialMethod = AuthCredentialMethod.DefaultAzureCredential,
        }, default);
        await store.SetActiveAsync("principal", default);
        var target = await Program.ResolvePowerPlatformApiTargetAsync(_directory);
        Assert.Equal(cloud, target.Cloud);
        var services = Configure(false, target: target);
        services.AddSingleton<ILegacyMsalTokenCacheBackend>(new EmptyLegacyCache());
        var profile = (await store.GetActiveProfileAsync(default))!;
        var credentials = new CapturedCredentials(profile, target);
        services.AddSingleton<IProfileCredentialProvider>(credentials);
        services.AddKeyedSingleton<HttpClient>("profile-environments", (_, _) => new(new InventoryHandler(target, useGlobalEndpoint: true)));
        services.AddAgentHostCopilotStudio(TextWriter.Null, target);
        Program.ConfigureConnectionConsent(services, target, false);
        using var provider = services.BuildServiceProvider();
        var facade = provider.GetRequiredService<IAgentHostingOperations>();
        Assert.True((await facade.GetAuthStatusAsync(default)).SignedIn);
        Assert.NotNull(provider.GetRequiredService<IProfileResourceTokenProvider>());
        Assert.NotNull(provider.GetRequiredService<IProfileEnvironmentClientFactory>());
        Assert.NotNull(provider.GetRequiredService<Microsoft.CopilotStudio.Sync.IWorkspaceSynchronizer>());
        Assert.NotNull(provider.GetRequiredService<IConnectionConsentFlow>());
        Assert.Null(credentials.Acquired);
        var args = verb == "clear" ? new[] { "auth", verb }
            : verb == "list" ? new[] { "env", "list", "--json" } : new[] { verb };
        var error = new StringWriter();
        var exit = await new Hosting.AgentHostCli(facade, services: new Hosting.FacadeHandlerProvider(
            facade, provider.GetRequiredService<IAuthProfileOperations>()))
            .InvokeAsync(args, new StringWriter(), error, false);
        if (verb == "list")
        {
            Assert.Equal(ExitCodes.Usage, exit);
            Assert.Null(credentials.Acquired);
        }
        else
        {
            Assert.True(exit == 0, error.ToString());
            Assert.Null(credentials.Acquired);
        }
    }

    [Theory]
    [InlineData(CloudInstance.UsNat, AuthPrincipalType.User)]
    [InlineData(CloudInstance.UsSec, AuthPrincipalType.User)]
    [InlineData(CloudInstance.UsNat, AuthPrincipalType.ServicePrincipal)]
    [InlineData(CloudInstance.UsSec, AuthPrincipalType.ServicePrincipal)]
    public async Task NationalConsentDefersItsDependenciesAndPreservesAppOnlyPreflight(CloudInstance cloud, AuthPrincipalType principal)
    {
        var target = PowerPlatformApiTargetSelection.TargetFor(cloud, PowerPlatformApiRing.Production);
        var services = new ServiceCollection();
        Program.ConfigureConnectionConsent(services, target, false);
        using var provider = services.BuildServiceProvider();
        var flow = provider.GetRequiredService<IConnectionConsentFlow>();
        var environment = new CopilotEnvironmentContext
        {
            EnvironmentId = "national", TenantId = EnvironmentFixtures.ContosoTenant,
            DataverseOrganization = new Uri("https://unverified.invalid/"),
            Context = new(new AuthProfile
            {
                AccountKey = "principal", Username = "", Cloud = cloud, PrincipalType = principal,
            }, target),
        };
        if (principal == AuthPrincipalType.User)
            await Assert.ThrowsAsync<EndpointTrustException>(() => flow.CreateConnectionAsync(environment, "connector", false, default));
        else
            await Assert.ThrowsAsync<UserPrincipalRequiredException>(() => flow.CreateConnectionAsync(environment, "connector", false, default));
    }

    private sealed class EmptyLegacyCache : ILegacyMsalTokenCacheBackend
    {
        public IDisposable AcquireLease(CancellationToken ct) => new Lease();
        public Task<byte[]?> ReadAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => throw new InvalidOperationException("Acquisition is forbidden.");
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    public static IEnumerable<object[]> ValidInteractionArguments()
    {
        yield return [new[] { "auth", "login" }, true];
        yield return [new[] { "auth", "login", "--json" }, true];
        foreach (var name in new[] { "--non-interactive", OptionCatalog.Alias("--non-interactive") })
        {
            foreach (string[] option in new string[][]
            {
                [name], [name + "=true"], [name + "=false"], [name + ":true"], [name + ":false"],
                [name, "true"], [name, "false"], [name + "=TRUE"], [name + "=False"],
                [name, "TRUE"], [name, "False"],
            })
            {
                string[] args = ["auth", "login", .. option];
                var (parsed, flag) = ParseInteractionReference(args);
                if (parsed.Errors.Count == 0)
                    yield return [args, !parsed.GetValue(flag)];
            }
        }
    }

    private static (ParseResult Parsed, Option<bool> Flag) ParseInteractionReference(string[] args)
    {
        var root = new RootCommand();
        var flag = new Option<bool>("--non-interactive", OptionCatalog.Alias("--non-interactive")) { Recursive = true };
        root.Add(flag);
        root.Add(new Option<bool>("--json", OptionCatalog.Alias("--json")) { Recursive = true });
        var auth = new Command("auth");
        auth.Add(new Command("login"));
        root.Add(auth);
        return (root.Parse(args), flag);
    }

    [Theory]
    [MemberData(nameof(ValidInteractionArguments))]
    public void BootstrapInteractionPolicyMatchesTheActualBooleanParser(string[] args, bool allowed)
    {
        Assert.Equal(allowed, Hosting.AgentHostCli.ResolveInteractionAllowed(args, new TestFeatureFlags(FeatureName.LegacyAuth)));
    }

    [Theory]
    [InlineData("--account=--non-interactive=true")]
    [InlineData("--account=-ni=true")]
    [InlineData("-acc=--non-interactive=true")]
    [InlineData("-acc=-ni=true")]
    public void OptionValuesAreNotGlobalInteractionFlags(string account)
    {
        Assert.True(Hosting.AgentHostCli.ResolveInteractionAllowed(["auth", "login", account], new TestFeatureFlags(FeatureName.LegacyAuth)));
    }

    public static IEnumerable<object[]> InvalidInteractionArguments() =>
    [
        [new[] { "auth", "login", "--non-interactive=not-a-boolean" }],
        [new[] { "auth", "login", "-ni=1" }],
        [new[] { "auth", "login", "--non-interactive=false", "--unknown=value" }],
        [new[] { "auth", "login", "--non-interactive", "false", "unmatched" }],
    ];

    [Theory]
    [MemberData(nameof(InvalidInteractionArguments))]
    public void InvalidInputsNeverGrantInteractionPermission(string[] args)
    {
        Assert.NotEmpty(ParseInteractionReference(args).Parsed.Errors);
        Assert.False(Hosting.AgentHostCli.ResolveInteractionAllowed(args, new TestFeatureFlags(FeatureName.LegacyAuth)));
    }

    [Theory]
    [MemberData(nameof(InvalidInteractionArguments))]
    public async Task InvalidInputsAreRejectedBeforeRegisteredAuthenticationOrSourceAcquisition(string[] args)
    {
        var source = new CountingDeveloperSource();
        var flags = new TestFeatureFlags(FeatureName.LegacyAuth);
        var services = Configure(Hosting.AgentHostCli.ResolveInteractionAllowed(args, flags));
        services.AddSingleton<IProfileAzureCredentialSourceFactory>(source);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(2, await new Hosting.AgentHostCli(provider.GetRequiredService<IAgentHostingOperations>(), featureFlags: flags)
            .InvokeAsync(args, new StringWriter(), new StringWriter(), false));
        Assert.Equal(0, source.Constructions);
        Assert.Equal(0, source.TokenCalls);
        Assert.False(Directory.Exists(_directory));
    }

    [Theory]
    [InlineData("--non-interactive=true")]
    [InlineData("-ni=true")]
    public async Task ExplicitNoninteractiveBooleansBlockCreateAndLoginBeforeAnyInteractiveDependency(string option)
    {
        var allowed = Hosting.AgentHostCli.ResolveInteractionAllowed(["auth", "login", option], new TestFeatureFlags(FeatureName.LegacyAuth));
        var services = Configure(allowed);
        services.AddSingleton(new AgentHostAuthOptions
        {
            ConfigDirectory = _directory, ClientId = "invalid-client-must-never-be-parsed",
            InteractionAllowed = allowed,
        });
        using var provider = services.BuildServiceProvider();
        var create = await Assert.ThrowsAsync<InteractionRequiredException>(() =>
            provider.GetRequiredService<IAuthProfileOperations>().CreateAsync(new(), default));
        Assert.Equal(12007, create.ErrorCode);
        Assert.Equal(3, create.ExitCode);
        var login = await Assert.ThrowsAsync<InteractionRequiredException>(() =>
            provider.GetRequiredService<IAuthenticationSession>().LoginWithDeviceCodeAsync(new(),
                _ => throw new InvalidOperationException("Device callback is forbidden."), default));
        Assert.Equal(12007, login.ErrorCode);
        Assert.Equal(3, login.ExitCode);
        Assert.False(Directory.Exists(_directory));
    }

    [Theory]
    [MemberData(nameof(ValidInteractionArguments))]
    public async Task RegisteredDeveloperPinnedRenewalUsesParsedInvocationPolicyBeforeSourceConstruction(string[] args, bool allowed)
    {
        using var stage = new ProfileCredentialTests.Harness();
        stage.Acquisition.Next = ProfileCredentialTests.DacToken(ProfileAzureSourceId.AzureCli);
        var profile = await stage.Provider.AuthenticateAsync(new()
        {
            ManagedIdentity = true, Scopes = ["https://service.test/.default"],
        }, default);
        stage.Profiles.Items.Add(profile);
        await stage.Provider.CompleteCreationAsync(profile, default);
        try
        {
            var source = new CountingDeveloperSource();
            var services = Configure(Hosting.AgentHostCli.ResolveInteractionAllowed(args, new TestFeatureFlags(FeatureName.LegacyAuth)),
                configDirectory: stage.Directory);
            services.AddSingleton<IOwnedProtectedStorageBackend>(stage.Backend);
            services.AddSingleton<IAuthProfileStore>(stage.Profiles);
            services.AddSingleton<IProfileAzureCredentialSourceFactory>(source);
            using var provider = services.BuildServiceProvider();
            var credentials = provider.GetRequiredService<IProfileCredentialProvider>();
            var failure = await Record.ExceptionAsync(() =>
                credentials.AcquireAsync(profile, ["https://service.test/.default"], null, default));
            Assert.Equal(allowed ? 1 : 0, source.Constructions);
            Assert.Equal(allowed ? 1 : 0, source.TokenCalls);
            if (allowed) Assert.Null(failure);
            else Assert.IsType<InteractionRequiredException>(failure);
        }
        finally
        {
            stage.Profiles.Items.Clear();
            await stage.Provider.RemoveOwnedCredentialAsync(profile, default);
        }
    }

    private sealed class CountingDeveloperSource : IProfileAzureCredentialSourceFactory
    {
        public int Constructions { get; private set; }
        public int TokenCalls { get; private set; }
        public IReadOnlyList<ProfileAzureSourceId> GetInitialSources(ProfileCredentialRuntimeOptions runtime, AuthorityInfo authority) =>
            throw new InvalidOperationException("Renewal must not discover sources.");
        public TokenCredential Create(ProfileAzureSourceId source, ProfileCredentialRuntimeOptions runtime, AuthorityInfo authority)
        {
            Assert.Equal(ProfileAzureSourceId.AzureCli, source);
            Constructions++;
            return new Credential(this);
        }
        private sealed class Credential(CountingDeveloperSource owner) : TokenCredential
        {
            public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            {
                owner.TokenCalls++;
                return new(ProfileCredentialTests.DacToken(ProfileAzureSourceId.AzureCli).AccessToken, DateTimeOffset.MaxValue);
            }
            public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
                ValueTask.FromResult(GetToken(requestContext, cancellationToken));
        }
    }

    [Theory]
    [InlineData(AuthCredentialMethod.DefaultAzureCredential, AuthPrincipalType.User)]
    [InlineData(AuthCredentialMethod.DefaultAzureCredential, AuthPrincipalType.ServicePrincipal)]
    [InlineData(AuthCredentialMethod.ClientSecret, AuthPrincipalType.ServicePrincipal)]
    [InlineData(AuthCredentialMethod.Certificate, AuthPrincipalType.ServicePrincipal)]
    public async Task MetadataAndPrincipalStatusNeverInitializeAnyCredentialOrNativeCache(AuthCredentialMethod method, AuthPrincipalType principal)
    {
        using var provider = Configure(false, _ => "invalid-irrelevant-secret-value").BuildServiceProvider();
        var profile = await provider.GetRequiredService<IAuthProfileManagementStore>().CreateAsync(new()
        {
            AccountKey = "principal", Username = "", CredentialMethod = method, PrincipalType = principal,
            CredentialReference = "FAKE_PRIVATE_REFERENCE_CANARY",
        }, default);
        Assert.Single((await provider.GetRequiredService<IAuthProfileOperations>().ListAsync(default)).Profiles);
        await provider.GetRequiredService<IAuthProfileOperations>().SelectAsync(
            new() { Selector = new(Index: 1), NonInteractive = true }, default);
        Assert.Empty(await provider.GetRequiredService<IProfileCachedAccountReader>().GetAccountsAsync(profile, default));
        Assert.NotNull(provider.GetRequiredService<MsalPublicClientProvider>());
        Assert.NotNull(provider.GetRequiredService<EnvironmentSelectionService>());
        var facade = provider.GetRequiredService<IAgentHostingOperations>();
        Assert.True((await facade.GetAuthStatusAsync(default)).SignedIn);
        Assert.Equal(0, await new Hosting.AgentHostCli(facade).InvokeAsync(["--help"], new StringWriter(), new StringWriter(), false));
        var host = new Hosting.AgentHostCli(facade, services: new Hosting.FacadeHandlerProvider(
            facade, provider.GetRequiredService<IAuthProfileOperations>()));
        foreach (string[] args in new string[][]
        {
            ["auth", "list"], ["auth", "status"], ["auth", "select", "--index", "1"],
            ["auth", "name", "--index", "1", "--name", "Dev"],
            ["auth", "who"],
        })
        {
            var output = new StringWriter();
            var error = new StringWriter();
            Assert.Equal(0, await host.InvokeAsync([.. args, "--json", "--non-interactive=true"], output, error, false));
            Assert.DoesNotContain("FAKE_PRIVATE_REFERENCE_CANARY", output.ToString() + error);
            Assert.DoesNotContain("invalid-irrelevant-secret-value", output.ToString() + error);
        }
    }

    [Fact]
    public async Task NoninteractiveCreateFailsBeforeNativeCachesOrCredentialAcquisition()
    {
        using var provider = Configure(false).BuildServiceProvider();
        var error = await Assert.ThrowsAsync<InteractionRequiredException>(() =>
            provider.GetRequiredService<IAuthProfileOperations>().CreateAsync(new(), default));
        Assert.Equal(3, error.ExitCode);
        Assert.False(Directory.Exists(_directory));
    }

    [Theory]
    [InlineData("--deviceCode", 12007, 3)]
    [InlineData("--applicationId", 99002, 2)]
    [InlineData("--certificatePassword", 99002, 2)]
    public async Task ActualHostRejectsCreationBeforeRegisteredSourcesOrStorage(string option, int code, int exit)
    {
        var services = Configure(false);
        var source = new CountingDeveloperSource();
        services.AddSingleton<IProfileAzureCredentialSourceFactory>(source);
        using var provider = services.BuildServiceProvider();
        var facade = provider.GetRequiredService<IAgentHostingOperations>();
        var host = new Hosting.AgentHostCli(facade, services: new Hosting.FacadeHandlerProvider(
            facade, provider.GetRequiredService<IAuthProfileOperations>()));
        string[] args = option == "--deviceCode"
            ? ["auth", "create", option, "--non-interactive=true", "--json"]
            : ["auth", "create", "-mi", option, "FAKE_INVALID_INPUT", "--non-interactive=true", "--json"];
        var output = new StringWriter();
        Assert.Equal(exit, await host.InvokeAsync(args, output, new StringWriter(), false));
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal(code, json.RootElement.GetProperty("errorCode").GetInt32());
        Assert.DoesNotContain("FAKE_INVALID_INPUT", output.ToString());
        Assert.Equal(0, source.Constructions);
        Assert.Equal(0, source.TokenCalls);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void HostCapturesApprovedRuntimeInputsWithoutEagerValidation()
    {
        var inputs = new Dictionary<string, string>
        {
            ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "github-url", ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "github-secret",
            ["MSAGENT_ADO_ID_TOKEN_REQUEST_URL"] = "ado-url", ["MSAGENT_ADO_ID_TOKEN_REQUEST_TOKEN"] = "ado-secret",
            ["AZURE_TENANT_ID"] = "invalid-tenant", ["AZURE_CLIENT_ID"] = "invalid-client",
            ["AZURE_CLIENT_SECRET"] = "client-secret", ["AZURE_CLIENT_CERTIFICATE_PATH"] = "missing.pfx",
            ["AZURE_CLIENT_CERTIFICATE_PASSWORD"] = "password", ["AZURE_FEDERATED_TOKEN_FILE"] = "missing-token",
            ["AZURE_TOKEN_CREDENTIALS"] = "AzureCliCredential",
        };
        using var provider = Configure(false, name => inputs.GetValueOrDefault(name)).BuildServiceProvider();
        var runtime = provider.GetRequiredService<ProfileCredentialRuntimeOptions>();
        inputs.Clear();
        Assert.Equal("ado-url", runtime.AzureDevOpsRequestUrl);
        Assert.Equal("ado-secret", runtime.AzureDevOpsRequestToken);
        Assert.Equal("github-secret", runtime.GitHubRequestToken);
        Assert.Equal("client-secret", runtime.AzureClientSecret);
        Assert.Equal("password", runtime.AzureCertificatePassword);
        Assert.Equal("missing-token", runtime.AzureFederatedTokenFile);
        Assert.Equal("AzureCliCredential", runtime.AzureCredentialSelection);
    }

    [Fact]
    public void InstalledEnvironmentCompositionAcceptsCapturedSovereignAndStagedProfiles()
    {
        using var provider = Configure(false).BuildServiceProvider();
        var target = PowerPlatformApiTargetSelection.TargetFor(CloudInstance.China);
        var profile = new AuthProfile { ProfileId = "staged", AccountKey = "principal", Username = "", Cloud = CloudInstance.China };
        Assert.False(provider.GetRequiredService<EnvironmentSelectionService>().IsRetargeted(profile));
        var factory = provider.GetRequiredService<IProfileEnvironmentClientFactory>();
        Assert.NotNull(factory.CreateClient(new(profile, target)));
        Assert.NotNull(provider.GetRequiredService<IProfileResourceTokenProvider>());
        Assert.Same(provider.GetRequiredService<IProfileCredentialProvider>(), provider.GetRequiredService<IProfileConsentTokenAcquisition>());
    }

    [Fact]
    public async Task ContainerDisposesOnlyInitializedOwnedStorage()
    {
        var backend = new DisposableBackend();
        var services = new ServiceCollection().AddSingleton<IClock>(new FixedClock(DateTimeOffset.UnixEpoch));
        Program.ConfigureProfileAuthentication(services, new() { ConfigDirectory = _directory },
            PowerPlatformApiTargetConfig.Public, _ => null, () => backend,
            () => throw new InvalidOperationException("Unused legacy cache must not initialize."));
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Null(await provider.GetRequiredService<IOwnedProtectedStorageBackend>()
                .ReadAsync(new(OwnedProtectedStorageKind.TokenCache, Guid.NewGuid().ToString("N")), default));
            Assert.False(backend.Disposed);
        }
        Assert.True(backend.Disposed);
    }

    [Fact]
    public async Task NoninteractiveLegacyLoginDoesNotConstructItsInvalidConfiguredClient()
    {
        using var provider = Configure(false).BuildServiceProvider();
        var session = provider.GetRequiredService<IAuthenticationSession>();
        await Assert.ThrowsAsync<InteractionRequiredException>(() => session.LoginWithDeviceCodeAsync(new(),
            _ => throw new InvalidOperationException("Device callback is forbidden."), default));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void UnrelatedInvalidConsentSettingsDoNotPreventMetadataComposition()
    {
        var services = new ServiceCollection().AddSingleton<IClock>(new FixedClock(DateTimeOffset.UnixEpoch));
        Program.ConfigureProfileAuthentication(services, new()
        {
            ConfigDirectory = _directory, GraphClientId = "invalid-secret-value", ArmClientId = "invalid-secret-value",
        }, PowerPlatformApiTargetConfig.Public, _ => null,
            () => throw new InvalidOperationException("Native construction is forbidden."),
            () => throw new InvalidOperationException("Legacy construction is forbidden."));
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IAuthProfileOperations>());
    }

    [Fact]
    public async Task CapturedGeographyCompositionDoesNotUseGlobalSelectedAccountProvider()
    {
        var services = Configure(false);
        services.AddSingleton<ISelectedAccountTokenProvider>(new ForbiddenSelectedTokens());
        using var provider = services.BuildServiceProvider();
        Assert.Null(await provider.GetRequiredService<IEnvironmentGeographyClient>().GetGeographyAsync(new("env", "tenant"), default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeographyCompositionUsesOnlyTheOptInDiagnosticSink(bool debug)
    {
        var output = new StringWriter();
        var services = Configure(false);
        if (debug) services.AddSingleton(new TelemetryRoutingDiagnostics(output));
        services.AddSingleton<ISelectedAccountTokenProvider>(new ForbiddenSelectedTokens());
        using var provider = services.BuildServiceProvider();

        Assert.Null(await provider.GetRequiredService<IEnvironmentGeographyClient>()
            .GetGeographyAsync(new("private-environment", "private-tenant"), default));

        if (debug)
            Assert.Contains("captured-geography-context-unavailable", output.ToString());
        else
            Assert.Empty(output.ToString());
        Assert.DoesNotContain("private-environment", output.ToString());
        Assert.DoesNotContain("private-tenant", output.ToString());
    }

    [Fact]
    public async Task CapturedBrokerGeographyReachesClusterWithTheExactProfilesToken()
    {
        var target = PowerPlatformApiTargetConfig.Public;
        var profile = new AuthProfile
        {
            ProfileId = "selected-broker", AccountKey = "selected-account", Username = "selected@example.test",
            CredentialMethod = AuthCredentialMethod.Broker,
            CredentialReference = OwnedProfileReferences.New(false).Value,
            TenantId = EnvironmentFixtures.ContosoTenant, ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
        };
        var credentials = new SelectedProfileTokens();
        var output = new StringWriter();
        var diagnostics = new TelemetryRoutingDiagnostics(output);
        var services = Configure(false);
        services.AddSingleton(diagnostics);
        services.AddSingleton<IProfileSelectedAccountTokenAcquisition>(credentials);
        services.AddSingleton<ISelectedAccountTokenProvider>(new ForbiddenSelectedTokens());
        var handler = new StubHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"geoLongName":"europe"}"""),
        });
        services.AddKeyedSingleton<HttpClient>("profile-geography", new HttpClient(handler));
        using var provider = services.BuildServiceProvider();
        var contexts = provider.GetRequiredService<Hosting.CapturedProfileClients>();
        ResolvedEnvironmentTarget environment = new("11111111-2222-3333-4444-555555555555", profile.TenantId);
        contexts.Capture(environment, new(profile, target));
        var resolver = new Hosting.CapturedProfileTelemetryDestinationResolver(contexts,
            provider.GetRequiredService<IEnvironmentGeographyClient>(), target, true, null, diagnostics,
            new FileTelemetryCollectorCache(_directory, TimeProvider.System, diagnostics));

        var destination = await resolver.ResolveAsync(TelemetryEnvironmentTarget.Resolved([environment]), default);

        Assert.Equal(TelemetryLocation.Europe, destination!.Location);
        Assert.Same(profile, credentials.Profile);
        Assert.Equal(profile.TenantId, credentials.Tenant);
        Assert.StartsWith("Bearer ", Assert.Single(handler.Requests).Authorization);
        Assert.Contains("TokenAvailable", output.ToString());
        Assert.Contains("ResponseReceived httpStatus=200", output.ToString());
        Assert.Contains("geography=europe", output.ToString());
        Assert.DoesNotContain(profile.AccountKey, output.ToString());
        Assert.DoesNotContain(profile.TenantId, output.ToString());

        var cachedOutput = new StringWriter();
        var cachedDiagnostics = new TelemetryRoutingDiagnostics(cachedOutput);
        var cachedResolver = new Hosting.CapturedProfileTelemetryDestinationResolver(contexts,
            provider.GetRequiredService<IEnvironmentGeographyClient>(), target, true, null, cachedDiagnostics,
            new FileTelemetryCollectorCache(_directory, TimeProvider.System, cachedDiagnostics));

        Assert.Equal(TelemetryLocation.Europe, (await cachedResolver.ResolveAsync(
            TelemetryEnvironmentTarget.Resolved([environment]), default))!.Location);
        Assert.Single(handler.Requests);
        Assert.Equal(1, credentials.Calls);
        Assert.Contains("cache-hit collector=EU", cachedOutput.ToString());
        Assert.DoesNotContain("TokenAcquisitionStarted", cachedOutput.ToString());
    }

    [Theory]
    [InlineData(false, "Global")]
    [InlineData(true, "Global")]
    [InlineData(false, "Europe")]
    public async Task TargetlessTelemetryUsesOnlyTheActiveProfilesExactCachedEnvironment(bool useOverride, string collector)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var environment = profile.DefaultEnvironment!;
        if (useOverride)
        {
            environment = environment with { EnvironmentId = "env-override" };
            await provider.GetRequiredService<IEnvironmentSelectionStore>().SetActiveAsync(environment, default);
        }
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        var location = Enum.Parse<TelemetryLocation>(collector);
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new(environment.EnvironmentId, environment.TenantId), location, default);
        string cachePath = Path.Combine(_directory, "telemetry", "collector-cache.json");
        byte[] cachedBytes = await File.ReadAllBytesAsync(cachePath);
        var geography = new CountingGeography();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output);
        output.GetStringBuilder().Clear();

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile);

        Assert.Equal(location, transport.Destination?.Location);
        Assert.Equal(0, geography.Calls);
        Assert.Contains("stage=cache-hit", output.ToString());
        Assert.DoesNotContain("environmentId", Assert.IsType<string>(transport.Payload));
        Assert.DoesNotContain(environment.EnvironmentId, output.ToString());
        Assert.DoesNotContain(profile.TenantId!, output.ToString());
        Assert.Equal(cachedBytes, await File.ReadAllBytesAsync(cachePath));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("wrong-tenant")]
    [InlineData("wrong-environment")]
    [InlineData("unowned-selection")]
    [InlineData("invalid-selection")]
    [InlineData("invalid-cache")]
    [InlineData("stale-selection")]
    [InlineData("explicit-target")]
    [InlineData("conflicting-targets")]
    [InlineData("invalid-target")]
    [InlineData("too-many-targets")]
    [InlineData("resource-target")]
    [InlineData("invalid-resource-target")]
    [InlineData("conflicting-resource-targets")]
    [InlineData("mixed-resource-targets")]
    [InlineData("live-test-target")]
    public async Task TargetlessTelemetryCannotUseAnUnconfirmedOrUnrelatedCacheEntry(string scenario)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var time = new ManualTimeProvider();
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, time, new(output));
        if (scenario != "missing")
            await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
                new(scenario == "wrong-environment" ? "other-environment" : profile.DefaultEnvironment!.EnvironmentId,
                    scenario == "wrong-tenant" ? EnvironmentFixtures.FabrikamTenant : profile.TenantId!),
                TelemetryLocation.Global, default);
        if (scenario == "expired") time.Advance(TimeSpan.FromHours(24));
        var geography = new CountingGeography();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output);
        var store = provider.GetRequiredService<IAuthProfileManagementStore>();
        if (scenario == "unowned-selection")
        {
            await provider.GetRequiredService<IEnvironmentSelectionStore>().SetActiveAsync(
                profile.DefaultEnvironment! with { Owner = null, DefaultGeneration = null }, default);
            profile = await store.CreateAsync(new() { AccountKey = "other-account", Username = "other@example.test",
                TenantId = profile.TenantId }, default);
        }
        if (scenario == "stale-selection")
        {
            await provider.GetRequiredService<IEnvironmentSelectionStore>().SetActiveAsync(profile.DefaultEnvironment!, default);
            profile = await store.SetDefaultEnvironmentAsync(profile.ProfileId, profile.Revision,
                profile.DefaultEnvironment! with { EnvironmentId = "env-current" }, default);
        }
        if (scenario == "invalid-selection")
            await provider.GetRequiredService<IEnvironmentSelectionStore>().SetActiveAsync(
                profile.DefaultEnvironment! with { ApiAudience = "https://invalid.example.test" }, default);
        if (scenario == "invalid-cache")
            await File.WriteAllTextAsync(Path.Combine(_directory, "telemetry", "collector-cache.json"), "{");
        if (scenario == "explicit-target")
            provider.GetRequiredService<Hosting.CapturedProfileClients>().Capture(
                new("env-explicit", profile.TenantId!), new(profile, PowerPlatformApiTargetConfig.Public));
        output.GetStringBuilder().Clear();

        var transport = await FlushProfileCacheSessionAsync(resolver, session =>
        {
            if (scenario == "conflicting-targets")
            {
                session.ObserveResolvedEnvironment(new("env-default", profile.TenantId!));
                session.ObserveResolvedEnvironment(new("env-default", EnvironmentFixtures.FabrikamTenant));
            }
            if (scenario == "invalid-target")
                session.ObserveResolvedEnvironment(new("", profile.TenantId!));
            if (scenario == "explicit-target")
            {
                session.ObserveResolvedEnvironment(new("env-explicit", profile.TenantId!));
                session.ObserveResources(AgentTypes.McsAgent, environmentId: "env-explicit");
            }
            if (scenario == "too-many-targets")
                for (int index = 0; index < 5; index++)
                    session.ObserveResolvedEnvironment(new("env-" + index, profile.TenantId!));
            if (scenario is "resource-target" or "conflicting-resource-targets")
                session.ObserveResources(AgentTypes.McsAgent, environmentId: "env-resource");
            if (scenario == "conflicting-resource-targets")
                session.ObserveResources(AgentTypes.McsAgent, environmentId: "other-resource");
            if (scenario == "invalid-resource-target")
                session.ObserveResources(AgentTypes.McsAgent, environmentId: "invalid/resource");
            if (scenario == "mixed-resource-targets")
            {
                session.ObserveResolvedEnvironment(new("env-default", profile.TenantId!));
                session.ObserveResources(AgentTypes.McsAgent, environmentId: "env-resource");
            }
            if (scenario == "live-test-target")
            {
                var accessor = new CommandTelemetrySessionAccessor();
                using var scope = accessor.Push(session);
                var registry = ManagedAgentFixtures.Store();
                var targetResolver = new LiveTestTargetResolver(registry, registry, new AgentConfigLocator(),
                    ManagedAgentFixtures.Identities(), new CommandTelemetryAgentObserver(accessor));
                targetResolver.Resolve(new LiveTestTargetRequest
                {
                    SchemaName = "sample_schema", EnvironmentId = "env-live-target",
                    TenantId = profile.TenantId, DeploymentName = "sample-deployment",
                });
            }
        }, profile: profile, path: scenario == "live-test-target"
            ? CommandTelemetryPath.FromMetadata(["test", "ask"]) : null);

        Assert.Equal(TelemetryLocation.Europe, transport.Destination?.Location);
        Assert.Equal(scenario == "explicit-target" ? 1 : 0, geography.Calls);
        Assert.DoesNotContain("stage=cache-hit", output.ToString());
        Assert.DoesNotContain(profile.TenantId!, output.ToString());
        Assert.DoesNotContain(_directory, output.ToString());
        if (scenario == "invalid-selection")
            Assert.Contains("profile-environment-failed", output.ToString());
        if (scenario == "missing")
            Assert.False(File.Exists(Path.Combine(_directory, "telemetry", "collector-cache.json")));
        if (scenario is not ("conflicting-targets" or "invalid-target" or "too-many-targets" or "explicit-target" or "resource-target" or "live-test-target"))
            Assert.DoesNotContain("environmentId", Assert.IsType<string>(transport.Payload));
    }

    [Theory]
    [InlineData("collector")]
    [InlineData("ring")]
    [InlineData("cloud")]
    [InlineData("logout")]
    public async Task ExternalProfileChangesCannotRerouteAnAttributedBatch(string change)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new(profile.DefaultEnvironment!.EnvironmentId, profile.TenantId!), TelemetryLocation.Europe, default);
        var geography = new CountingGeography();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output);
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new("env-current", EnvironmentFixtures.FabrikamTenant), TelemetryLocation.Global, default);

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile, mutate: async _ =>
        {
            if (change == "logout")
                await provider.GetRequiredService<IAuthProfileStore>().ClearAsync(default);
            else
                await provider.GetRequiredService<IAuthProfileManagementStore>().CreateAsync(profile with
                {
                    ProfileId = "", AccountKey = "other-account", TenantId = EnvironmentFixtures.FabrikamTenant,
                    Cloud = change == "cloud" ? CloudInstance.UsGov : CloudInstance.Public,
                    Ring = change == "ring" ? PowerPlatformApiTargetConfig.Test.Ring : PowerPlatformApiRing.Production,
                    DefaultEnvironment = change is "ring" or "cloud" ? null
                        : profile.DefaultEnvironment! with { EnvironmentId = "env-current", TenantId = EnvironmentFixtures.FabrikamTenant },
                }, default);
        });

        Assert.Equal(TelemetryLocation.Europe, transport.Destination?.Location);
        Assert.Equal("powerappsclient", transport.Destination?.AppName);
        Assert.Contains(profile.TenantId!, Assert.IsType<string>(transport.Payload));
        Assert.DoesNotContain(EnvironmentFixtures.FabrikamTenant, transport.Payload!);
        Assert.Equal(0, geography.Calls);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("before", false)]
    [InlineData("after", true)]
    [InlineData("during", false)]
    [InlineData("metadata", true)]
    public async Task InventoryUsesTheAttributedActiveProfileRatherThanTheLatestSelection(string switchTiming, bool sends)
    {
        var observer = new CommandTelemetryTenantObserver();
        var tokens = new ObservedInventoryTokens(observer);
        var services = Configure(false);
        services.AddSingleton<IProfileResourceTokenProvider>(tokens);
        using var http = new HttpClient(new StubHttpMessageHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                value = new[] { new { name = "env-inventory", properties = new
                { tenantId = tokens.Profile!.TenantId, apiEndpoint = "https://advertised.api.powerplatform.com" } } },
            })),
        }));
        services.AddKeyedSingleton<HttpClient>("profile-environments", http);
        using var provider = services.BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var externalStore = new FileAuthProfileStore(Path.Combine(_directory, AgentHostAuthOptions.ProfilesFileName));
        var other = await externalStore.CreateAsync(profile with
        {
            ProfileId = "", AccountKey = "other-account", TenantId = EnvironmentFixtures.FabrikamTenant,
            DefaultEnvironment = profile.DefaultEnvironment! with
            { EnvironmentId = "env-other", TenantId = EnvironmentFixtures.FabrikamTenant },
        }, default);
        await externalStore.SetActiveAsync(profile.ProfileId, default);
        profile = Assert.IsType<AuthProfile>(await externalStore.GetActiveProfileAsync(default));
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new(profile.DefaultEnvironment!.EnvironmentId, profile.TenantId!), TelemetryLocation.Global, default);
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new(other.DefaultEnvironment!.EnvironmentId, other.TenantId!), TelemetryLocation.Europe, default);
        var geography = new CountingGeography();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output, observer);
        var inventoryTenants = new List<string>();
        async Task ListInventoryAsync()
        {
            var result = await provider.GetRequiredService<EnvironmentSelectionService>().ListAsync(default);
            inventoryTenants.Add(Assert.Single(result.Environments).TenantId);
        }
        output.GetStringBuilder().Clear();

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile, tenantObserver: observer,
            path: CommandTelemetryPath.FromMetadata(["env", "list"]), targetsAgent: false, mutate: async _ =>
        {
            if (switchTiming == "before") await externalStore.SetActiveAsync(other.ProfileId, default);
            if (switchTiming == "metadata")
                await externalStore.SetDefaultEnvironmentAsync(profile.ProfileId, profile.Revision,
                    profile.DefaultEnvironment! with { DisplayName = "Updated default" }, default);
            await ListInventoryAsync();
            if (switchTiming == "after") await externalStore.SetActiveAsync(other.ProfileId, default);
            if (switchTiming == "during")
            {
                await externalStore.SetActiveAsync(other.ProfileId, default);
                await ListInventoryAsync();
                await externalStore.SetActiveAsync(profile.ProfileId, default);
                await ListInventoryAsync();
            }
        });

        Assert.Equal(switchTiming == "during" ? [profile.TenantId!, other.TenantId!, profile.TenantId!]
            : new[] { switchTiming == "before" ? other.TenantId! : profile.TenantId! }, inventoryTenants);
        if (sends)
        {
            Assert.Equal(TelemetryLocation.Global, transport.Destination?.Location);
            Assert.Contains(profile.TenantId!, Assert.IsType<string>(transport.Payload));
            Assert.DoesNotContain(other.TenantId!, transport.Payload!);
        }
        else
        {
            Assert.Null(transport.Destination);
            Assert.Null(transport.Payload);
            Assert.Contains("reason=captured-profile-mismatch", output.ToString());
            Assert.DoesNotContain("stage=cache-", output.ToString());
        }
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain(profile.TenantId!, output.ToString());
        Assert.DoesNotContain(other.TenantId!, output.ToString());
    }

    [Theory]
    [InlineData("account", false)]
    [InlineData("tenant", false)]
    [InlineData("ring", false)]
    [InlineData("same", true)]
    [InlineData("metadata", true)]
    public async Task ResolvedProductContextMustMatchTheAttributionProfile(string change, bool matches)
    {
        var services = Configure(false);
        services.AddSingleton<IResolvedEnvironmentObserver>(sp => new Hosting.CapturedProfileEnvironmentObserver(
            sp.GetRequiredService<Hosting.CapturedProfileClients>(), new CapturedObserver()));
        using var provider = services.BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var output = new StringWriter();
        var geography = new CountingGeography();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output);
        var store = provider.GetRequiredService<IAuthProfileManagementStore>();
        var target = change == "ring" ? PowerPlatformApiTargetConfig.Test : PowerPlatformApiTargetConfig.Public;
        var environment = profile.DefaultEnvironment! with
        {
            EnvironmentId = "env-product", ApiAudience = target.Audience,
            ApiEndpoint = new UriBuilder(target.GlobalEndpoint) { Host = "advertised." + target.GlobalEndpoint.Host }.Uri,
            TenantId = change == "tenant" ? EnvironmentFixtures.FabrikamTenant : profile.TenantId!,
        };
        var productProfile = change switch
        {
            "same" => profile,
            "metadata" => await store.SetDefaultEnvironmentAsync(profile.ProfileId, profile.Revision, environment, default),
            _ => await store.CreateAsync(profile with
            {
                ProfileId = "", AccountKey = change == "account" ? "other-account" : profile.AccountKey,
                TenantId = environment.TenantId, Ring = target.Ring, DefaultEnvironment = environment,
            }, default),
        };
        await cache.WriteAsync(target,
            new(productProfile.DefaultEnvironment!.EnvironmentId, productProfile.TenantId!), TelemetryLocation.Global, default);
        output.GetStringBuilder().Clear();

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile, mutate: async session =>
        {
            var resolved = await provider.GetRequiredService<EnvironmentSelectionService>().ResolveForCommandAsync(null, default);
            session.ObserveResolvedEnvironment(new(resolved.EnvironmentId, resolved.TenantId));
        });

        if (matches)
        {
            Assert.Equal(TelemetryLocation.Global, transport.Destination?.Location);
            Assert.Equal("powerappsclient", transport.Destination?.AppName);
            Assert.Contains(profile.TenantId!, Assert.IsType<string>(transport.Payload));
        }
        else
        {
            Assert.Null(transport.Destination);
            Assert.Null(transport.Payload);
            Assert.Contains("reason=captured-profile-mismatch", output.ToString());
            Assert.DoesNotContain("stage=cache-", output.ToString());
        }
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain(profile.AccountKey, output.ToString());
        Assert.DoesNotContain(profile.TenantId!, output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InInvocationSovereignSwitchNeverSendsEvenWhenProfileReadsFail(bool corruptProfileFile)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        var geography = new CountingGeography();
        var observer = new CommandTelemetryTenantObserver();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output, observer);
        string profilePath = Path.Combine(_directory, AgentHostAuthOptions.ProfilesFileName);
        var store = new FileAuthProfileStore(profilePath, observer);

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile,
            tenantObserver: observer, mutate: async _ =>
        {
            await store.CreateAsync(new()
            {
                AccountKey = "sovereign-account", Username = "sovereign@example.test",
                TenantId = EnvironmentFixtures.FabrikamTenant, Cloud = CloudInstance.UsGov,
            }, default);
            if (corruptProfileFile) await File.WriteAllTextAsync(profilePath, "{");
        });

        Assert.Null(transport.Destination);
        Assert.Null(transport.Payload);
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain("stage=cache-", output.ToString());
    }

    [Fact]
    public async Task UnresolvedProfileMutationSuppressesSending()
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        var geography = new CountingGeography();
        var observer = new CommandTelemetryTenantObserver();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output, observer);

        var transport = await FlushProfileCacheSessionAsync(resolver,
            _ => observer.ObserveProfileMutation(1), profile, observer);

        Assert.Null(transport.Destination);
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain("stage=cache-", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InInvocationPublicSwitchUpdatesTenantAndRouteWithoutRereadingProfiles(bool nonproduction)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new("env-current", EnvironmentFixtures.FabrikamTenant), TelemetryLocation.Global, default);
        var geography = new CountingGeography();
        var observer = new CommandTelemetryTenantObserver();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output, observer);
        string profilePath = Path.Combine(_directory, AgentHostAuthOptions.ProfilesFileName);
        var store = new FileAuthProfileStore(profilePath, observer);

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile,
            tenantObserver: observer, mutate: async _ =>
        {
            await store.CreateAsync(profile with
            {
                ProfileId = "", AccountKey = "other-account", TenantId = EnvironmentFixtures.FabrikamTenant,
                Ring = nonproduction ? PowerPlatformApiTargetConfig.Test.Ring : PowerPlatformApiRing.Production,
                DefaultEnvironment = nonproduction ? null : profile.DefaultEnvironment! with
                { EnvironmentId = "env-current", TenantId = EnvironmentFixtures.FabrikamTenant },
            }, default);
            await File.WriteAllTextAsync(profilePath, "{");
        });

        Assert.Equal(TelemetryLocation.Global, transport.Destination?.Location);
        Assert.Equal(nonproduction ? "powerappsclientnonprod" : "powerappsclient", transport.Destination?.AppName);
        Assert.Contains(EnvironmentFixtures.FabrikamTenant, Assert.IsType<string>(transport.Payload));
        Assert.DoesNotContain(profile.TenantId!, transport.Payload!);
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain("profile-environment-failed", output.ToString());
    }

    [Fact]
    public async Task InInvocationLogoutClearsTheProfileCacheHintAndTenant()
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public,
            new(profile.DefaultEnvironment!.EnvironmentId, profile.TenantId!), TelemetryLocation.Global, default);
        var geography = new CountingGeography();
        var observer = new CommandTelemetryTenantObserver();
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output, observer);
        var store = new FileAuthProfileStore(Path.Combine(_directory, AgentHostAuthOptions.ProfilesFileName), observer);
        output.GetStringBuilder().Clear();

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile,
            tenantObserver: observer, mutate: _ => store.ClearAsync(default));

        Assert.Equal(TelemetryLocation.Europe, transport.Destination?.Location);
        Assert.DoesNotContain("tenantId", Assert.IsType<string>(transport.Payload));
        Assert.DoesNotContain("stage=cache-", output.ToString());
        Assert.Equal(0, geography.Calls);
    }

    private static Task<AuthProfile> CreateTelemetryProfileAsync(IServiceProvider provider) =>
        provider.GetRequiredService<IAuthProfileManagementStore>().CreateAsync(new()
        {
            AccountKey = "telemetry-account", Username = "telemetry@example.test",
            TenantId = EnvironmentFixtures.ContosoTenant, DefaultEnvironment = new()
            {
                EnvironmentId = "env-default", DisplayName = "Default", TenantId = EnvironmentFixtures.ContosoTenant,
                ApiAudience = PowerPlatformApiTargetConfig.Public.Audience,
                ApiEndpoint = new Uri("https://advertised.api.powerplatform.com"),
            },
        }, default);

    private static Hosting.CapturedProfileTelemetryDestinationResolver CreateProfileCacheResolver(
        IServiceProvider provider, AuthProfile bootstrapProfile, FileTelemetryCollectorCache cache,
        CountingGeography geography, StringWriter output, CommandTelemetryTenantObserver? tenantObserver = null)
    {
        var contexts = provider.GetRequiredService<Hosting.CapturedProfileClients>();
        return ActivatorUtilities.CreateInstance<Hosting.CapturedProfileTelemetryDestinationResolver>(provider,
            contexts, geography,
            PowerPlatformApiTargetSelection.TargetFor(bootstrapProfile.Cloud, bootstrapProfile.Ring),
            true, tenantObserver ?? new CommandTelemetryTenantObserver(),
            new TelemetryRoutingDiagnostics(output), cache);
    }

    private static async Task<ProfileCacheTransport> FlushProfileCacheSessionAsync(
        ITelemetryDestinationResolver resolver, Action<CommandTelemetrySession>? observe = null,
        AuthProfile? profile = null, CommandTelemetryTenantObserver? tenantObserver = null,
        Func<CommandTelemetrySession, Task>? mutate = null, CommandTelemetryPath? path = null, bool targetsAgent = true)
    {
        var transport = new ProfileCacheTransport();
        await using var session = new CommandTelemetrySession(resolver,
            new FixedClock(DateTimeOffset.UnixEpoch), "1.2.3-test", tenantObserver: tenantObserver,
            selectedProfile: CommandTelemetryProfileContext.FromProfile(profile), transport: transport,
            profileSnapshot: profile is null ? null : CommandTelemetryProfileSnapshot.FromProfile(profile));
        using IDisposable? scope = session.EnterObservationScope();
        session.RecordAttempt(path ?? CommandTelemetryPath.FromMetadata(["agent", "show"]), targetsAgent: targetsAgent);
        observe?.Invoke(session);
        if (mutate is not null) await mutate(session);
        session.RecordOutcome(CommandTelemetryOutcome.Success);
        await session.DisposeAsync();
        return transport;
    }

    private sealed class ProfileCacheTransport : ICommandTelemetryTransport
    {
        internal TelemetryDestination? Destination { get; private set; }
        internal string? Payload { get; private set; }
        public ValueTask<HttpStatusCode> SendAsync(string payload, TelemetryDestination destination, CancellationToken cancellationToken)
        {
            Destination = destination;
            Payload = payload;
            return ValueTask.FromResult(HttpStatusCode.OK);
        }
    }

    private sealed class SelectedProfileTokens : IProfileSelectedAccountTokenAcquisition
    {
        internal int Calls { get; private set; }
        internal AuthProfile? Profile { get; private set; }
        internal string? Tenant { get; private set; }
        public Task<TokenAcquisitionResult?> TryAcquireSelectedTokenAsync(AuthProfile profile,
            IReadOnlyList<string> scopes, string targetTenantId, CancellationToken ct)
        {
            Calls++;
            Profile = profile;
            Tenant = targetTenantId;
            return Task.FromResult<TokenAcquisitionResult?>(new()
            {
                AccessToken = FakeJwt.Create(tenantId: targetTenantId),
                TenantId = targetTenantId, ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
            });
        }
    }

    [Theory]
    [InlineData(false, "target-unclassified")]
    [InlineData(true, "captured-context-unavailable-or-ambiguous")]
    public async Task CapturedDestinationExplainsEarlyNoSend(bool targetKnown, string reason)
    {
        var output = new StringWriter();
        using var provider = Configure(false).BuildServiceProvider();
        var geography = new CountingGeography();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        ResolvedEnvironmentTarget environment = new("private-environment", "private-tenant");
        await cache.WriteAsync(PowerPlatformApiTargetConfig.Public, environment, TelemetryLocation.Europe, default);
        output.GetStringBuilder().Clear();
        var resolver = new Hosting.CapturedProfileTelemetryDestinationResolver(
            provider.GetRequiredService<Hosting.CapturedProfileClients>(), geography,
            PowerPlatformApiTargetConfig.Public, targetKnown, null, new(output), cache);

        Assert.Null(await resolver.ResolveAsync(TelemetryEnvironmentTarget.Resolved(
            [environment]), default));

        Assert.Equal(0, geography.Calls);
        Assert.Contains(reason, output.ToString());
        Assert.Contains("collector=none", output.ToString());
        Assert.DoesNotContain("stage=cache-", output.ToString());
        Assert.DoesNotContain("private-environment", output.ToString());
        Assert.DoesNotContain("private-tenant", output.ToString());
    }

    [Fact]
    public async Task GeographySkipsCapturedWorkloadWithoutConstructingAnySource()
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = new AuthProfile
        {
            ProfileId = "inactive", AccountKey = "principal", Username = "",
            PrincipalType = AuthPrincipalType.ServicePrincipal, CredentialMethod = AuthCredentialMethod.ClientSecret,
            Cloud = CloudInstance.UsGov,
        };
        var factory = provider.GetRequiredService<IProfileEnvironmentClientFactory>();
        _ = factory.CreateClient(new(profile, PowerPlatformApiTargetSelection.TargetFor(profile.Cloud)));
        Assert.Null(await provider.GetRequiredService<IEnvironmentGeographyClient>().GetGeographyAsync(new("env", "tenant"), default));
    }

    [Fact]
    public async Task PlaintextOptInAppliesOnlyToTokenCachesAndNeverCredentials()
    {
        using var backend = new DeferredOwnedProtectedStorage(
            () => new FailingProtectedStorage(NativeStorageFailure.Unavailable), _directory);
        var token = new OwnedProtectedStorageReference(OwnedProtectedStorageKind.TokenCache, Guid.NewGuid().ToString("N"));
        await backend.WriteAsync(token, new byte[] { 1, 2, 3 }, default);
        Assert.Equal(new byte[] { 1, 2, 3 }, await backend.ReadAsync(token, default));
        await Assert.ThrowsAsync<CacheProtectionUnavailableException>(() => backend.WriteAsync(
            new(OwnedProtectedStorageKind.Credential, Guid.NewGuid().ToString("N")), new byte[] { 4, 5, 6 }, default));
    }

    [Fact]
    public async Task TokenPlaintextOptInNeverHidesMalformedNativeStorage()
    {
        using var backend = new DeferredOwnedProtectedStorage(
            () => new FailingProtectedStorage(NativeStorageFailure.Malformed), _directory);
        await Assert.ThrowsAsync<CacheProtectionUnavailableException>(() => backend.ReadAsync(
            new(OwnedProtectedStorageKind.TokenCache, Guid.NewGuid().ToString("N")), default));
        Assert.False(Directory.Exists(_directory));
    }

    private sealed class FailingProtectedStorage(NativeStorageFailure failure) : OwnedProtectedStorageBackend("fake")
    {
        protected override Task<byte[]?> ReadCoreAsync(OwnedProtectedStorageReference reference, CancellationToken ct) =>
            throw new NativeStorageException(failure);
        protected override Task WriteCoreAsync(OwnedProtectedStorageReference reference, byte[] data, CancellationToken ct) =>
            throw new NativeStorageException(failure);
        protected override Task ClearCoreAsync(OwnedProtectedStorageReference reference, CancellationToken ct) =>
            throw new NativeStorageException(failure);
    }

    [Theory]
    [InlineData("Production", true, null)]
    [InlineData("Test", false, "product-target-mismatch")]
    [InlineData("UsGov", false, "cloud-no-send")]
    public async Task FailedProfileCreationCannotCrossProductCloudOrRing(string cloud, bool sends, string? reason)
    {
        var target = cloud switch
        {
            "Test" => PowerPlatformApiTargetConfig.Test,
            "UsGov" => PowerPlatformApiTargetSelection.TargetFor(CloudInstance.UsGov),
            _ => PowerPlatformApiTargetConfig.Public,
        };
        var staged = new AuthProfile
        {
            ProfileId = Guid.NewGuid().ToString("N"), AccountKey = "staged-account", Username = "",
            ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId, TenantId = EnvironmentFixtures.ContosoTenant,
            Cloud = target.Cloud, Ring = target.Ring, Authority = target.Authority.AuthorityUrl.AbsoluteUri,
            PrincipalType = AuthPrincipalType.ServicePrincipal, CredentialMethod = AuthCredentialMethod.ClientSecret,
        };
        var observer = new CommandTelemetryTenantObserver();
        var services = Configure(false);
        services.AddSingleton<IProfileCredentialProvider>(new CapturedCredentials(staged, target, observer, allowCleanup: true));
        using var http = new HttpClient(new InventoryHandler(target));
        services.AddKeyedSingleton<HttpClient>("profile-environments", http);
        using var provider = services.BuildServiceProvider();
        var output = new StringWriter();
        var geography = new CountingGeography();
        var resolver = new Hosting.CapturedProfileTelemetryDestinationResolver(
            provider.GetRequiredService<Hosting.CapturedProfileClients>(), geography,
            PowerPlatformApiTargetConfig.Public, true, observer, new(output),
            new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output)));
        var transport = new ProfileCacheTransport();
        await using var session = new CommandTelemetrySession(resolver,
            new FixedClock(DateTimeOffset.UnixEpoch), "1.2.3-test", tenantObserver: observer,
            transport: transport, profileSnapshot: CommandTelemetryProfileSnapshot.FromProfile(null));
        using var scope = session.EnterObservationScope();
        session.RecordAttempt(CommandTelemetryPath.FromMetadata(["auth", "create"]));

        await Assert.ThrowsAsync<UserPrincipalRequiredException>(() =>
            provider.GetRequiredService<IAuthProfileOperations>().CreateAsync(new()
            {
                Target = target, Tenant = staged.TenantId, ApplicationId = staged.ClientId,
                ClientSecret = "synthetic-create-secret", Environment = "missing-environment", NonInteractive = true,
            }, default));
        session.RecordOutcome(CommandTelemetryOutcome.Failure);
        await session.DisposeAsync();

        Assert.Null(await provider.GetRequiredService<IAuthProfileStore>().GetActiveProfileAsync(default));
        if (sends)
        {
            Assert.Equal(TelemetryLocation.Europe, transport.Destination?.Location);
            Assert.Equal("powerappsclient", transport.Destination?.AppName);
            Assert.Contains(staged.TenantId!, Assert.IsType<string>(transport.Payload));
        }
        else
        {
            Assert.Null(transport.Destination);
            Assert.Null(transport.Payload);
            Assert.Contains("reason=" + reason, output.ToString());
        }
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain("stage=cache-", output.ToString());
        Assert.DoesNotContain(staged.TenantId!, output.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task InventoryRingMustMatchTheProposedIngestionRing(bool productTest, bool attributionTest)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var productTarget = productTest ? PowerPlatformApiTargetConfig.Test : PowerPlatformApiTargetConfig.Public;
        var attributionTarget = attributionTest ? PowerPlatformApiTargetConfig.Test : PowerPlatformApiTargetConfig.Public;
        var profile = (await CreateTelemetryProfileAsync(provider)) with { Ring = attributionTarget.Ring };
        var contexts = provider.GetRequiredService<Hosting.CapturedProfileClients>();
        contexts.CreateClient(new(profile with { Ring = productTarget.Ring }, productTarget));
        var output = new StringWriter();
        var geography = new CountingGeography();
        var resolver = new Hosting.CapturedProfileTelemetryDestinationResolver(
            contexts, geography, PowerPlatformApiTargetConfig.Public, true, null, new(output));

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile);

        if (productTest == attributionTest)
        {
            Assert.Equal(attributionTest ? TelemetryLocation.Global : TelemetryLocation.Europe, transport.Destination?.Location);
            Assert.Equal(attributionTest ? "powerappsclientnonprod" : "powerappsclient", transport.Destination?.AppName);
            Assert.Contains(profile.TenantId!, Assert.IsType<string>(transport.Payload));
        }
        else
        {
            Assert.Null(transport.Destination);
            Assert.Null(transport.Payload);
            Assert.Contains("reason=product-target-mismatch", output.ToString());
        }
        Assert.Equal(0, geography.Calls);
        Assert.DoesNotContain("stage=cache-", output.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IncompatibleProductContextCannotBeHiddenByALaterPublicContext(bool inventory, bool sovereign)
    {
        using var provider = Configure(false).BuildServiceProvider();
        var profile = await CreateTelemetryProfileAsync(provider);
        var contexts = provider.GetRequiredService<Hosting.CapturedProfileClients>();
        var target = sovereign ? PowerPlatformApiTargetSelection.TargetFor(CloudInstance.UsGov) : PowerPlatformApiTargetConfig.Test;
        var context = new EnvironmentResolutionContext(profile with { Cloud = target.Cloud, Ring = target.Ring }, target);
        if (inventory)
            contexts.CreateClient(context);
        else
            contexts.Capture(new("env-gov", profile.TenantId!), context);
        contexts.Capture(new("env-public", profile.TenantId!), new(profile, PowerPlatformApiTargetConfig.Public));
        var output = new StringWriter();
        var geography = new CountingGeography();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        var resolver = CreateProfileCacheResolver(provider, profile, cache, geography, output);

        var transport = await FlushProfileCacheSessionAsync(resolver, profile: profile);

        Assert.Null(transport.Destination);
        Assert.Equal(0, geography.Calls);
        Assert.Contains("reason=" + (sovereign ? "cloud-no-send" : "product-target-mismatch"), output.ToString());
        Assert.DoesNotContain("stage=cache-", output.ToString());
    }

    [Fact]
    public async Task StagedEnvironmentValidationRetainsItsCapturedSovereignProfile()
    {
        var services = Configure(false);
        var store = new FileAuthProfileStore(Path.Combine(_directory, AgentHostAuthOptions.ProfilesFileName));
        var target = PowerPlatformApiTargetSelection.TargetFor(CloudInstance.China);
        var captured = new AuthProfile
        {
            ProfileId = Guid.NewGuid().ToString("N"), AccountKey = "china-app", Username = "",
            ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId, TenantId = EnvironmentFixtures.ContosoTenant,
            Cloud = CloudInstance.China, Authority = target.Authority.AuthorityUrl.AbsoluteUri,
            PrincipalType = AuthPrincipalType.User, CredentialMethod = AuthCredentialMethod.Browser,
        };
        await store.CreateAsync(new() { AccountKey = "public-app", Username = "" }, default);
        var credentials = new CapturedCredentials(captured, target);
        services.AddSingleton<IProfileCredentialProvider>(credentials);
        using var http = new HttpClient(new InventoryHandler(target));
        services.AddKeyedSingleton<HttpClient>("profile-environments", http);
        using var provider = services.BuildServiceProvider();
        var operations = provider.GetRequiredService<IAuthProfileOperations>();

        await operations.CreateAsync(new AuthCreateRequest
        {
            Target = target, Tenant = captured.TenantId,
            Username = "operator", Password = "synthetic-create-password", Environment = "env-china", NonInteractive = true,
        }, default);
        Assert.Equal("env-china", credentials.Completed?.DefaultEnvironment?.EnvironmentId);

        Assert.Equal(captured, credentials.Acquired);
        Assert.Equal(captured.TenantId, credentials.Tenant);
        Assert.Equal([new PpapiScopeBuilder().DefaultScope(target.Audience)], credentials.Scopes);
        var destination = new Hosting.CapturedProfileTelemetryDestinationResolver(
            provider.GetRequiredService<Hosting.CapturedProfileClients>(),
            provider.GetRequiredService<IEnvironmentGeographyClient>(), PowerPlatformApiTargetConfig.Public, true, null);
        Assert.False(destination.ActivationAvailable);
        Assert.Null(await destination.ResolveAsync(
            TelemetryEnvironmentTarget.Resolved([new("env-china", captured.TenantId!)]), default));
    }

    private sealed class ObservedInventoryTokens(CommandTelemetryTenantObserver observer) : IProfileResourceTokenProvider
    {
        internal AuthProfile? Profile { get; private set; }
        public Task<ValidatedResourceToken> AcquireAsync(EnvironmentResolutionContext context, string audience,
            string tenantId, IReadOnlyList<string> requiredPermissions, CancellationToken cancellationToken,
            IReadOnlyList<string>? explicitScopes = null)
        {
            Profile = context.Profile;
            Assert.True(Profile.IsActive);
            observer.Observe(new(Guid.Parse(tenantId), null, Profile.AccountKey, Profile.ClientId));
            var token = new TokenAcquisitionResult
            {
                AccessToken = FakeJwt.Create(tenantId: tenantId), TenantId = tenantId, ExpiresOn = DateTimeOffset.MaxValue,
            };
            return Task.FromResult(new ValidatedResourceToken(token,
                PpapiTokenClaimsReader.Read(token.AccessToken), context, tenantId));
        }
    }

    private sealed class InventoryHandler(PowerPlatformApiTargetConfig target, bool useGlobalEndpoint = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(target.GlobalEndpoint.Host, request.RequestUri?.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    value = new[] { new { name = "env-china", properties = new
                    { tenantId = EnvironmentFixtures.ContosoTenant, apiEndpoint = useGlobalEndpoint ? target.GlobalEndpoint.AbsoluteUri : new UriBuilder(target.GlobalEndpoint)
                        { Host = "advertised." + target.GlobalEndpoint.Host }.Uri.AbsoluteUri } } },
                })),
            });
        }
    }

    [Fact]
    public async Task TelemetryCannotSubstituteAnotherProfileForAnAmbiguousEnvironment()
        {
            var target = PowerPlatformApiTargetSelection.TargetFor(CloudInstance.China);
            var profile = new AuthProfile
            {
                ProfileId = "profile-a", AccountKey = "app", Username = "", Cloud = CloudInstance.China,
                TenantId = EnvironmentFixtures.ContosoTenant, ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
                PrincipalType = AuthPrincipalType.User, CredentialMethod = AuthCredentialMethod.Browser,
            };
            using var http = new HttpClient(new InventoryHandler(target));
            var clients = new Hosting.CapturedProfileClients(http,
                new ProfileResourceTokenProvider(new CapturedCredentials(profile, target)), null);
            await clients.CreateClient(new(profile, target)).ListEnvironmentsAsync(default);
            await clients.CreateClient(new(profile with { ProfileId = "profile-b" }, target)).ListEnvironmentsAsync(default);
            Assert.Null(clients.For(new("env-china", profile.TenantId!)));
        }

    private sealed class CapturedCredentials(AuthProfile staged, PowerPlatformApiTargetConfig target,
        IAuthenticationResultObserver? observer = null, bool allowCleanup = false) : IProfileCredentialProvider
    {
        public AuthProfile? Acquired { get; private set; }
        public AuthProfile? Completed { get; private set; }
        public string? Tenant { get; private set; }
        public IReadOnlyList<string>? Scopes { get; private set; }
        public Task<AuthProfile> AuthenticateAsync(AuthCreateRequest request, CancellationToken ct)
        {
            observer?.Observe(new(Guid.Parse(staged.TenantId!), null, staged.AccountKey, staged.ClientId));
            return Task.FromResult(staged);
        }
        public Task<TokenAcquisitionResult> AcquireAsync(AuthProfile profile, IReadOnlyList<string> scopes, string? tenant, CancellationToken ct)
        {
            Acquired = profile; Scopes = scopes; Tenant = tenant;
            var payload = JsonSerializer.Serialize(new { aud = target.Audience, appid = profile.ClientId,
                tid = profile.TenantId, idtyp = profile.PrincipalType == AuthPrincipalType.ServicePrincipal ? "app" : "user",
                scp = profile.PrincipalType == AuthPrincipalType.User ? PowerPlatformApiPermissions.EnvironmentsRead : null });
            var token = "e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_') + ".signature";
            return Task.FromResult(new TokenAcquisitionResult
            { AccessToken = token, TenantId = profile.TenantId, ExpiresOn = DateTimeOffset.MaxValue });
        }

        public Task CompleteCreationAsync(AuthProfile profile, CancellationToken ct)
        { Completed = profile; return Task.CompletedTask; }
        public Task RemoveOwnedCredentialAsync(AuthProfile profile, CancellationToken ct) =>
            allowCleanup ? Task.CompletedTask : throw new InvalidOperationException("Cleanup was not expected.");
    }

    [Fact]
    public async Task DefaultEnvironmentObservationRetainsCapturedProfileWithoutInventoryOrActiveLookup()
    {
        var services = Configure(false);
        var observer = new CapturedObserver();
        services.AddSingleton<IResolvedEnvironmentObserver>(sp => new Hosting.CapturedProfileEnvironmentObserver(
            sp.GetRequiredService<Hosting.CapturedProfileClients>(), observer));
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IAuthProfileManagementStore>();
        var profile = await store.CreateAsync(new()
        {
            AccountKey = "sovereign", Username = "", TenantId = EnvironmentFixtures.ContosoTenant,
            Cloud = CloudInstance.UsGov, DefaultEnvironment = new()
            {
                EnvironmentId = "env-gov", TenantId = EnvironmentFixtures.ContosoTenant, DisplayName = "Gov",
                ApiAudience = PowerPlatformApiTargetSelection.TargetFor(CloudInstance.UsGov).Audience,
                ApiEndpoint = new Uri("https://advertised.api.gov.powerplatform.microsoft.us"),
            },
        }, default);
        var environment = await provider.GetRequiredService<EnvironmentSelectionService>().ResolveForCommandAsync(null, default);
        var context = provider.GetRequiredService<Hosting.CapturedProfileClients>().For(new("env-gov", profile.TenantId!));
        Assert.Equal(profile, context?.Profile);
        Assert.Equal(environment.Context, context);
        Assert.Equal(1, observer.Calls);
    }

    private sealed class CapturedObserver : IResolvedEnvironmentObserver
    {
        internal int Calls;
        public void Observe(ResolvedEnvironmentTarget target) => Calls++;
    }

    [Fact]
    public async Task TelemetryDoesNotCombineDifferentCapturedRevisionsOfOneProfile()
    {
        var target = PowerPlatformApiTargetConfig.Public;
        var profile = new AuthProfile
        {
            ProfileId = "profile-a", AccountKey = "account-a", Username = "user@example.test",
            Revision = 1, TenantId = EnvironmentFixtures.ContosoTenant,
        };
        using var http = new HttpClient(new InventoryHandler(target));
        var clients = new Hosting.CapturedProfileClients(http,
            new ProfileResourceTokenProvider(new CapturedCredentials(profile, target)), profile);
        ResolvedEnvironmentTarget first = new("env-first", profile.TenantId!);
        ResolvedEnvironmentTarget second = new("env-second", profile.TenantId!);
        clients.Capture(first, new(profile, target));
        clients.Capture(second, new(profile with { Revision = 2 }, target));
        var geography = new CountingGeography();
        var output = new StringWriter();
        var cache = new FileTelemetryCollectorCache(_directory, TimeProvider.System, new(output));
        await cache.WriteAsync(target, first, TelemetryLocation.Europe, default);
        await cache.WriteAsync(target, second, TelemetryLocation.Europe, default);
        output.GetStringBuilder().Clear();
        var resolver = new Hosting.CapturedProfileTelemetryDestinationResolver(
            clients, geography, target, true, null, new(output), cache);

        Assert.Null(await resolver.ResolveAsync(TelemetryEnvironmentTarget.Resolved([first, second]), default));
        Assert.Equal(0, geography.Calls);
        Assert.Contains("captured-context-conflict", output.ToString());
        Assert.DoesNotContain("stage=cache-", output.ToString());
        Assert.DoesNotContain(profile.ProfileId, output.ToString());
        Assert.DoesNotContain(profile.Username, output.ToString());
    }

    private sealed class CountingGeography : IEnvironmentGeographyClient
    {
        public int Calls { get; private set; }
        public Task<string?> GetGeographyAsync(ResolvedEnvironmentTarget target, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<string?>(null);
        }
    }

    [Fact]
    public async Task CachedLegacyUserStatusReadsOnlyTheInjectedDedicatedCache()
    {
        var services = Configure(false);
        var cache = new MetadataLegacyCache();
        services.AddSingleton<ILegacyMsalTokenCacheBackend>(cache);
        using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IAuthProfileManagementStore>().CreateAsync(new()
        {
            AccountKey = "22222222-2222-2222-2222-222222222222." + EnvironmentFixtures.ContosoTenant, Username = "legacy@contoso.test",
            TenantId = EnvironmentFixtures.ContosoTenant, ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
            CredentialMethod = AuthCredentialMethod.DeviceCode, PrincipalType = AuthPrincipalType.User,
        }, default);
        var status = await provider.GetRequiredService<IAgentHostingOperations>().GetAuthStatusAsync(default);
        Assert.True(cache.Reads > 0);
        Assert.True(status.SignedIn);
        Assert.Equal("legacy@contoso.test", status.Account);
    }

    private sealed class MetadataLegacyCache : ILegacyMsalTokenCacheBackend
    {
        internal int Reads;
        public IDisposable AcquireLease(CancellationToken ct) => new EmptyLease();
        public Task<byte[]?> ReadAsync(CancellationToken ct)
        {
            Reads++;
            var account = new Dictionary<string, string>
            {
                ["home_account_id"] = "22222222-2222-2222-2222-222222222222." + EnvironmentFixtures.ContosoTenant,
                ["environment"] = "login.microsoftonline.com", ["realm"] = EnvironmentFixtures.ContosoTenant,
                ["local_account_id"] = "22222222-2222-2222-2222-222222222222", ["username"] = "legacy@contoso.test", ["authority_type"] = "MSSTS",
                ["client_info"] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
                { uid = "22222222-2222-2222-2222-222222222222", utid = EnvironmentFixtures.ContosoTenant })),
            };
            var home = account["home_account_id"];
            var client = PowerPlatformApiPermissions.AgentHostCliApplicationId;
            return Task.FromResult<byte[]?>(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Account = new Dictionary<string, object>
                { [home + "-login.microsoftonline.com-" + EnvironmentFixtures.ContosoTenant] = account },
                RefreshToken = new Dictionary<string, object>
                {
                    [home + "-login.microsoftonline.com-refreshtoken-" + client + "--"] = new Dictionary<string, string>
                    {
                        ["home_account_id"] = home, ["environment"] = "login.microsoftonline.com",
                        ["credential_type"] = "RefreshToken", ["client_id"] = client, ["secret"] = "synthetic-refresh-token",
                    },
                },
            }));
        }
        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => throw new InvalidOperationException("Metadata must not write a token.");
        public Task ClearAsync(CancellationToken ct) => throw new InvalidOperationException("Metadata must not clear a cache.");
        private sealed class EmptyLease : IDisposable { public void Dispose() { } }
    }

    private sealed class ForbiddenSelectedTokens : ISelectedAccountTokenProvider
    {
        public Task<TokenAcquisitionResult?> TryAcquireTokenSilentAsync(string resource, string tenant, CancellationToken ct) =>
            throw new InvalidOperationException("Global active-profile acquisition is forbidden.");
    }

    private sealed class DisposableBackend : IOwnedProtectedStorageBackend, IDisposable
    {
        internal bool Disposed;
        public Task<byte[]?> ReadAsync(OwnedProtectedStorageReference reference, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task WriteAsync(OwnedProtectedStorageReference reference, ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;
        public Task ClearAsync(OwnedProtectedStorageReference reference, CancellationToken ct) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }
}

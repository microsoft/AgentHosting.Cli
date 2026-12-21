using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Hosting;
using Microsoft.Agents.Hosting.Cli.Tests.Copilot;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

public sealed class DeploymentAvailableModelsTests
{
    [Fact]
    public async Task ReadsTheDeploymentEnvironmentAndOnlySelectableModelsWithoutChangingState()
    {
        using var fixture = new Fixture();
        fixture.Catalog.Models =
        [
            Model("allowed-runtime", true) with { IsDefault = true, IsDefaultNewAgent = false },
            Model("denied", false),
            Model("unknown", null),
            Model("allowed-new-agent", true) with { IsDefault = false, IsDefaultNewAgent = true },
        ];
        var configPath = new AgentConfigLocator().ConfigFilePath(fixture.Workspace.Root);
        var before = File.ReadAllText(configPath);

        var result = await fixture.Handler.HandleAsync(fixture.Request, default);

        Assert.Equal("agent-1", result.AgentId);
        Assert.Equal("Contoso Agent", result.AgentDisplayName);
        Assert.Equal("slot-1", result.DeploymentId);
        Assert.Equal("production", result.DeploymentName);
        Assert.Equal("env-target", result.EnvironmentId);
        Assert.Equal(["allowed-runtime", "allowed-new-agent"], result.Models.Select(model => model.ModelSeries));
        Assert.True(result.Models[0].IsDefault);
        Assert.False(result.Models[0].IsDefaultNewAgent);
        Assert.False(result.Models[1].IsDefault);
        Assert.True(result.Models[1].IsDefaultNewAgent);
        Assert.Equal(1, result.UnavailableModelCount);
        Assert.Equal(1, result.UnknownAvailabilityModelCount);
        Assert.Contains(result.ToTextLines(), line => line.Contains("availability was not reported", StringComparison.Ordinal));
        Assert.Contains(result.ToTextLines(), line => line.Contains("not an individual-agent", StringComparison.Ordinal));
        Assert.Equal("env-target", fixture.Catalog.Environment?.EnvironmentId);
        Assert.Equal(EnvironmentFixtures.ContosoTenant, fixture.Catalog.Environment?.TenantId);
        Assert.NotNull(fixture.Catalog.Environment?.Context);
        Assert.Equal(1, fixture.Inventory.ListCalls);
        Assert.Equal(0, fixture.Selection.WriteCalls);
        Assert.Equal(before, File.ReadAllText(configPath));
    }

    [Fact]
    public async Task ReadsTheGatewayTheSelectedEnvironmentAdvertises()
    {
        using var fixture = new Fixture(selectedEnvironmentId: "env-target");
        var listedBefore = fixture.Inventory.ListCalls;

        await fixture.Handler.HandleAsync(fixture.Request, default);

        Assert.Equal(new Uri(CopilotTestFixtures.AgentManagementGateway), fixture.Catalog.Environment?.AgentManagementUrl);
        Assert.Equal(listedBefore + 1, fixture.Inventory.ListCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NeverInfersTheOnlyDeployment(string? deploymentName)
    {
        using var fixture = new Fixture();

        await Assert.ThrowsAsync<UsageException>(() =>
            fixture.Handler.HandleAsync(fixture.Request with { DeploymentName = deploymentName }, default));

        Assert.Equal(0, fixture.Inventory.ListCalls);
        Assert.Null(fixture.Catalog.Environment);
    }

    [Fact]
    public async Task DeploymentNameRequiresAnAgentEvenWhenTheProjectHoldsOnlyOne()
    {
        using var fixture = new Fixture();

        await Assert.ThrowsAsync<UsageException>(() =>
            fixture.Handler.HandleAsync(fixture.Request with { AgentId = null }, default));

        Assert.Equal(0, fixture.Inventory.ListCalls);
        Assert.Null(fixture.Catalog.Environment);
    }

    [Theory]
    [InlineData(AgentTypes.McsWorkflow)]
    [InlineData(AgentTypes.CodeAgent)]
    public async Task UnsupportedAgentTypesFailBeforeDiscoveryOrCatalogRequests(string agentType)
    {
        using var fixture = new Fixture(agentType);

        await Assert.ThrowsAsync<ManagedAgentException>(() =>
            fixture.Handler.HandleAsync(fixture.Request, default));

        Assert.Equal(0, fixture.Inventory.ListCalls);
        Assert.Null(fixture.Catalog.Environment);
    }

    [Fact]
    public async Task ADeploymentIdCannotEscapeTheExplicitAgentSelector()
    {
        using var fixture = new Fixture();
        fixture.Store.Add(fixture.Workspace.Root,
            ManagedAgentFixtures.Agent("agent-2", "Other Agent") with { AgentLocation = "other" });

        await Assert.ThrowsAsync<ManagedAgentException>(() =>
            fixture.Handler.HandleAsync(fixture.Request with
            {
                AgentId = "agent-2",
                DeploymentId = "slot-1",
                DeploymentName = null,
            }, default));

        Assert.Equal(0, fixture.Inventory.ListCalls);
        Assert.Null(fixture.Catalog.Environment);
    }

    [Fact]
    public async Task AnUnknownAgentNameFailsWithoutCallingTheService()
    {
        using var fixture = new Fixture();

        await Assert.ThrowsAsync<ManagedAgentException>(() =>
            fixture.Handler.HandleAsync(fixture.Request with { AgentId = null, AgentName = "Unknown Agent" }, default));

        Assert.Equal(0, fixture.Inventory.ListCalls);
        Assert.Null(fixture.Catalog.Environment);
    }

    [Fact]
    public async Task CatalogFailuresAndCancellationAreNotEmptySuccesses()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Handler.HandleAsync(fixture.Request, cancellation.Token));
        Assert.Equal(0, fixture.Inventory.ListCalls);

        fixture.Catalog.Failure = CopilotStudioException.ServiceError("list runtime models", "HTTP 403.");
        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() =>
            fixture.Handler.HandleAsync(fixture.Request, default));
        Assert.Same(fixture.Catalog.Failure, failure);
    }

    [Theory]
    [InlineData("--agent-name", "Contoso Agent", "--deployment-name", "production")]
    [InlineData("-an", "Contoso Agent", "-dn", "production")]
    [InlineData("--agent-id", "agent-1", "--deployment-name", "production")]
    [InlineData("-aid", "agent-1", "-dn", "production")]
    [InlineData("--deployment-id", "slot-1", null, null)]
    [InlineData("-did", "slot-1", null, null)]
    public async Task RealCommandUsesExistingSelectorsAndSerializesTheResolvedScope(
        string option, string value, string? deploymentOption, string? deploymentValue)
    {
        using var fixture = new Fixture();
        fixture.Catalog.Models = [Model("allowed", true), Model("disabled", false)];
        using var services = fixture.Services();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var arguments = new List<string>
        {
            "deployment", "available-models", "--project", fixture.Workspace.Root,
            option, value, "--json", "--non-interactive",
        };
        if (deploymentOption is not null)
        {
            arguments.Add(deploymentOption);
            arguments.Add(deploymentValue!);
        }

        var exit = await new AgentHostCli(new FakeOperations(), services: services)
            .InvokeAsync([.. arguments], stdout, stderr, color: false);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        using var document = JsonDocument.Parse(stdout.ToString());
        var root = document.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("models-listed", root.GetProperty("status").GetString());
        Assert.Equal("agent-1", root.GetProperty("agentId").GetString());
        Assert.Equal("slot-1", root.GetProperty("deploymentId").GetString());
        Assert.Equal("env-target", root.GetProperty("environmentId").GetString());
        Assert.Equal("environment-runtime-catalog", root.GetProperty("availabilityScope").GetString());
        var model = Assert.Single(root.GetProperty("models").EnumerateArray());
        Assert.Equal("allowed", model.GetProperty("modelSeries").GetString());
        Assert.Equal(JsonValueKind.Null, model.GetProperty("isDefault").ValueKind);
        Assert.Equal(JsonValueKind.Null, model.GetProperty("isDefaultNewAgent").ValueKind);
        Assert.Equal(1, root.GetProperty("unavailableModelCount").GetInt32());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("--agent-name", "Contoso Agent")]
    [InlineData("--deployment-name", "production")]
    [InlineData("--environment-id", "env-target")]
    public async Task RealCommandRejectsMissingSelectorsOrEnvironmentOverrides(string? option, string? value)
    {
        using var fixture = new Fixture();
        using var services = fixture.Services();
        var arguments = new List<string> { "deployment", "available-models", "--project", fixture.Workspace.Root, "--json" };
        if (option is not null)
        {
            arguments.Add(option);
            arguments.Add(value!);
        }
        var exit = await new AgentHostCli(new FakeOperations(), services: services)
            .InvokeAsync([.. arguments], new StringWriter(), new StringWriter(), color: false);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Equal(0, fixture.Inventory.ListCalls);
        Assert.Null(fixture.Catalog.Environment);
    }

    private static CopilotModelInfo Model(string series, bool? available) => new()
    {
        ModelSeries = series,
        DisplayName = series,
        IsAvailableForSelection = available,
    };

    private sealed class Fixture : IDisposable
    {
        public TemporaryWorkspace Workspace { get; } = new();
        public JsonAgentConfigStore Store { get; } = ManagedAgentFixtures.Store();
        public FakeEnvironmentClient Inventory { get; } = new(
            EnvironmentFixtures.Environment("env-1", instanceUrl: "https://home.crm.dynamics.com/"),
            EnvironmentFixtures.Environment("env-target", instanceUrl: "https://target.crm.dynamics.com/") with
            {
                AgentManagementUrl = CopilotTestFixtures.AgentManagementGateway,
            });
        public InMemoryEnvironmentSelectionStore Selection { get; } = new();
        public Catalog Catalog { get; } = new();
        public AgentDeploymentAvailableModelsHandler Handler { get; }
        public AgentDeploymentAvailableModelsRequest Request => new()
        {
            Project = Workspace.Root,
            AgentId = "agent-1",
            DeploymentName = "production",
        };

        public Fixture(string agentType = AgentTypes.McsAgent, string? selectedEnvironmentId = null)
        {
            Store.Add(Workspace.Root, ManagedAgentFixtures.Agent() with { AgentType = agentType });
            Store.Add(Workspace.Root, ManagedAgentFixtures.Deployment(
                name: "production", stage: DeploymentStages.Prod, environmentId: "env-target") with
            { AgentType = agentType });
            var profiles = InMemoryAuthProfileStore.SignedIn("op@contoso.com", EnvironmentFixtures.ContosoTenant);
            var selection = EnvironmentFixtures.Service(Inventory, Selection, profiles);
            if (selectedEnvironmentId is not null)
            {
                selection.SelectAsync(selectedEnvironmentId, CancellationToken.None).GetAwaiter().GetResult();
            }
            var environments = new CopilotEnvironmentResolver(
                selection,
                PowerPlatformCloudMap.ForCloud(Core.Auth.CloudInstance.Public));
            Handler = new(ManagedAgentFixtures.AgentResolver(Store), environments, Catalog);
        }

        public ServiceProvider Services() => new ServiceCollection()
            .AddSingleton<ICommandHandler<AgentDeploymentAvailableModelsRequest, AgentDeploymentAvailableModelsResult>>(Handler)
            .BuildServiceProvider();

        public void Dispose() => Workspace.Dispose();
    }

    private sealed class Catalog : IModelCatalogPort
    {
        public IReadOnlyList<CopilotModelInfo> Models { get; set; } = [];
        public CopilotEnvironmentContext? Environment { get; private set; }
        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<CopilotModelInfo>> ListModelsAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
        {
            Environment = environment;
            return Failure is null
                ? Task.FromResult(Models)
                : Task.FromException<IReadOnlyList<CopilotModelInfo>>(Failure);
        }
    }
}

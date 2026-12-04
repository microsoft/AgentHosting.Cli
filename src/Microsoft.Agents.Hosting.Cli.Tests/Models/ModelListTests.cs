using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Agents.Hosting.Cli.Tests.Models;

public sealed class ModelListTests
{
    [Fact]
    public async Task OnlyConfirmedSelectableModelsAreListedWithoutChangingSelections()
    {
        var (handler, catalog, inventory, selection) = Create();
        catalog.Models =
        [
            Model("allowed-runtime", true) with { IsDefault = true, IsDefaultNewAgent = false },
            Model("denied", false),
            Model("unknown", null),
            Model("allowed-new-agent", true) with { IsDefault = false, IsDefaultNewAgent = true },
        ];

        var result = await handler.HandleAsync(new() { EnvironmentId = "env-1" }, default);

        Assert.Equal(["allowed-runtime", "allowed-new-agent"], result.Models.Select(model => model.ModelSeries));
        Assert.True(result.Models[0].IsDefault);
        Assert.False(result.Models[0].IsDefaultNewAgent);
        Assert.False(result.Models[1].IsDefault);
        Assert.True(result.Models[1].IsDefaultNewAgent);
        Assert.Equal(1, result.UnavailableModelCount);
        Assert.Equal(1, result.UnknownAvailabilityModelCount);
        Assert.Contains(result.ToTextLines(), line => line.Contains("availability was not reported", StringComparison.Ordinal));
        Assert.Equal("env-1", catalog.Environment?.EnvironmentId);
        Assert.Equal(EnvironmentFixtures.ContosoTenant, catalog.Environment?.TenantId);
        Assert.NotNull(catalog.Environment?.Context);
        Assert.Equal(1, inventory.ListCalls);
        Assert.Equal(0, selection.WriteCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingExplicitEnvironmentFailsBeforeDiscovery(string environment)
    {
        var (handler, catalog, inventory, _) = Create();

        await Assert.ThrowsAsync<UsageException>(() => handler.HandleAsync(new() { EnvironmentId = environment }, default));

        Assert.Equal(0, inventory.ListCalls);
        Assert.Null(catalog.Environment);
    }

    [Fact]
    public async Task CatalogFailuresAndCancellationAreNotEmptySuccesses()
    {
        var (handler, catalog, inventory, _) = Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.HandleAsync(new() { EnvironmentId = "env-1" }, cancellation.Token));
        Assert.Equal(0, inventory.ListCalls);

        catalog.Failure = CopilotStudioException.ServiceError("list runtime models", "HTTP 403.");
        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() =>
            handler.HandleAsync(new() { EnvironmentId = "env-1" }, default));
        Assert.Same(catalog.Failure, failure);
    }

    [Theory]
    [InlineData("--environment-id")]
    [InlineData("-eid")]
    public async Task RealCommandDispatchesAndSerializesTheModelsOnlyResult(string option)
    {
        var (handler, catalog, _, _) = Create();
        catalog.Models = [Model("allowed", true), Model("disabled", false)];
        using var services = new ServiceCollection()
            .AddSingleton<ICommandHandler<ModelListRequest, ModelListResult>>(handler)
            .BuildServiceProvider();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await new AgentHostCli(new FakeOperations(), services: services)
            .InvokeAsync(["models", "list", option, "env-1", "--json", "--non-interactive"], stdout, stderr, color: false);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        using var document = JsonDocument.Parse(stdout.ToString());
        var root = document.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("models-listed", root.GetProperty("status").GetString());
        Assert.Equal("env-1", root.GetProperty("environmentId").GetString());
        var model = Assert.Single(root.GetProperty("models").EnumerateArray());
        Assert.Equal("allowed", model.GetProperty("modelSeries").GetString());
        Assert.Equal(JsonValueKind.Null, model.GetProperty("isDefault").ValueKind);
        Assert.Equal(JsonValueKind.Null, model.GetProperty("isDefaultNewAgent").ValueKind);
        Assert.Equal(1, root.GetProperty("unavailableModelCount").GetInt32());
    }

    [Fact]
    public async Task CommandRequiresAnEnvironmentEvenWithAnActiveProfile()
    {
        var (handler, catalog, inventory, _) = Create();
        using var services = new ServiceCollection()
            .AddSingleton<ICommandHandler<ModelListRequest, ModelListResult>>(handler)
            .BuildServiceProvider();
        var exit = await new AgentHostCli(new FakeOperations(), services: services)
            .InvokeAsync(["models", "list", "--json"], new StringWriter(), new StringWriter(), color: false);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Equal(0, inventory.ListCalls);
        Assert.Null(catalog.Environment);
    }

    private static CopilotModelInfo Model(string series, bool? available) => new()
    {
        ModelSeries = series,
        DisplayName = series,
        IsAvailableForSelection = available,
    };

    private static (ModelListHandler Handler, Catalog Catalog, FakeEnvironmentClient Inventory, InMemoryEnvironmentSelectionStore Selection) Create()
    {
        var inventory = new FakeEnvironmentClient(EnvironmentFixtures.Environment(
            "env-1", instanceUrl: "https://org.crm.dynamics.com/") with
        {
            AgentManagementUrl = "https://gateway.island.powerapps.com/",
        });
        var selection = new InMemoryEnvironmentSelectionStore();
        var profiles = InMemoryAuthProfileStore.SignedIn("op@contoso.com", EnvironmentFixtures.ContosoTenant);
        var environments = new CopilotEnvironmentResolver(
            EnvironmentFixtures.Service(inventory, selection, profiles),
            PowerPlatformCloudMap.ForCloud(Core.Auth.CloudInstance.Public));
        var catalog = new Catalog();
        return (new ModelListHandler(environments, catalog), catalog, inventory, selection);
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

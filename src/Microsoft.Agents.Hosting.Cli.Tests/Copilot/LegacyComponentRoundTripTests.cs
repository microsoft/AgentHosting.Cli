using System.Collections.Immutable;
using System.Net;
using System.Text;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;
using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.ObjectModel.Yaml;
using Microsoft.Agents.Platform.Content;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync;
using Microsoft.CopilotStudio.Sync.Dataverse;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class LegacyComponentRoundTripTests : IDisposable
{
    private const string AgentSchemaName = "cre98_agent";

    private const string TopicSchemaName = AgentSchemaName + ".topic.Greeting";

    private const string LegacySchemaName = "msdyn_bot_4aa1e92f62524ba19a0a94922940f529.TransferCall.dialog.fr_FR.lg";

    private const string Organization = "https://contoso.crm.dynamics.com/";

    private static readonly Guid LegacyId = Guid.NewGuid();

    private readonly CapturingPackageHandler _dataverseHandler = new(request => new HttpResponseMessage(request.Method == HttpMethod.Get ? HttpStatusCode.OK : HttpStatusCode.NoContent) { Content = new StringContent(request.Method == HttpMethod.Get ? "{\"value\":[]}" : string.Empty, Encoding.UTF8, "application/json") });

    private readonly AgentHostDataverseHttpClientAccessor _accessor;

    private readonly SyncDataverseClient _dataverse;

    private readonly CloudAgent _cloud = new(new BotEntity.Builder { SchemaName = new BotEntitySchemaName(AgentSchemaName) }.Build(), [Topic(), Legacy()]);

    private readonly TemporaryWorkspace _workspace = new(withProjectFile: false);

    private readonly ServiceProvider _services;

    public LegacyComponentRoundTripTests()
    {
        _accessor = new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider(), () => _dataverseHandler);
        _accessor.SetDataverseOrganization(new Uri(Organization));
        _dataverse = new SyncDataverseClient(_accessor);
        _dataverse.SetDataverseUrl(Organization);
        var services = new ServiceCollection().AddAgentHostCopilotStudio(TextWriter.Null, PowerPlatformApiTargetConfig.Public);
        services.Replace(ServiceDescriptor.Singleton<IIslandControlPlaneService>(_cloud));
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _accessor.Dispose();
        _workspace.Dispose();
    }

    [Fact]
    public async Task Push_AfterPullingALegacyComponentAndEditingAnUnrelatedTopic_NeitherUpdatesNorDeletesTheLegacyComponent()
    {
        var synchronizer = _services.GetRequiredService<IWorkspaceSynchronizer>();
        var folder = new DirectoryPath(_workspace.Root.Replace('\\', '/'));
        var syncInfo = new AgentSyncInfo { AgentId = Guid.NewGuid() };
        var references = new ReferenceTracker();
        await synchronizer.SaveSyncInfoAsync(folder, syncInfo);
        await synchronizer.CloneChangesAsync(folder, references, OperationContext(), _dataverse, syncInfo, CancellationToken.None);
        await synchronizer.ApplyTouchupsAsync(folder, references, CancellationToken.None);
        Assert.DoesNotContain(Directory.EnumerateFiles(_workspace.Root, "*", SearchOption.AllDirectories).Where(path => !Path.GetRelativePath(_workspace.Root, path).StartsWith(".mcs", StringComparison.Ordinal)), path => File.ReadAllText(path).Contains("TransferCall", StringComparison.Ordinal));
        var topicFile = Assert.Single(Directory.GetFiles(Path.Combine(_workspace.Root, "topics")));
        File.WriteAllText(topicFile, File.ReadAllText(topicFile).Replace("Topic.unused", "Topic.edited", StringComparison.Ordinal));
        var localDefinition = await WorkspaceDefinitionReader.ReadAsync(synchronizer, folder, checkKnowledgeFiles: true, CancellationToken.None);
        await WorkspaceDefinitionReader.RequireSynchronizableAsync(synchronizer, folder, localDefinition, CancellationToken.None);

        await synchronizer.PushLocalChangesAsync(folder, OperationContext(), localDefinition, _dataverse, syncInfo, cloudFlowMetadata: null, ImmutableArray<SyncDataverseClient.AIPromptMetadata>.Empty, CancellationToken.None);

        Assert.Equal(TopicSchemaName, Assert.IsType<BotComponentUpdate>(Assert.Single(Assert.Single(_cloud.Saves).BotComponentChanges)).Component?.SchemaNameString);
        Assert.DoesNotContain(_dataverseHandler.Requests, request => request.Method != HttpMethod.Get && request.Uri.ToString().Contains(LegacyId.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(LegacySchemaName, File.ReadAllText(Path.Combine(_workspace.Root, ".mcs", "botdefinition.json")), StringComparison.Ordinal);
    }

    private static DialogComponent Topic() => new(schemaName: TopicSchemaName, displayName: "Greeting", description: string.Empty, id: Guid.NewGuid(), parentBotComponentId: default, dialog: CodeSerializer.Deserialize<BotElement>("kind: AdaptiveDialog\nbeginDialog:\n  kind: OnRecognizedIntent\n  id: main\n  intent: {}\n  actions:\n    - kind: SendActivity\n      id: sendMessage\n      activity: \"{Topic.unused}\"\n") as DialogBase ?? throw new InvalidOperationException("The topic fixture is not a dialog."));

    private static LegacyOrUnknownComponent Legacy() => new LegacyOrUnknownComponent.Builder { Id = LegacyId, Version = 1, SchemaName = LegacySchemaName, ComponentTypeInt = 7, Content = "# TransferCall\n- Transfert de l'appel" }.Build();

    private static AuthoringOperationContext OperationContext() => new(new PrincipalObjectReference(Guid.NewGuid(), Guid.Empty), new CdsOrganizationInfo(Guid.NewGuid(), new Uri(Organization), pvaSolutionVersion: new Version(1, 0), dvTableSearchGlossaryAndSynonymsSolutionVersion: new Version(1, 0), dvTableSearchSolutionVersion: new Version(1, 0)), new BotReference("environment", Guid.NewGuid()), null, false);

    private static PvaComponentChangeSet ChangeSet(string changeToken, IEnumerable<BotComponentChange> componentChanges, BotEntity? bot = null) => new(botComponentChanges: componentChanges, connectorDefinitionChanges: null, environmentVariableChanges: null, connectionReferenceChanges: null, aIPluginOperationChanges: null, componentCollectionChanges: null, dataverseTableSearchChanges: null, dataverseTableSearchEntityConfigurationChanges: null, connectedAgentDefinitionChanges: null, bot: bot, changeToken: changeToken);

    private sealed class CloudAgent(BotEntity bot, IReadOnlyList<BotComponentBase> components) : IIslandControlPlaneService
    {
        public List<PvaComponentChangeSet> Saves { get; } = [];

        public void SetIslandBaseEndpoint(string baseEndpoint)
        {
        }

        public void SetConnectionContext(string baseEndpoint, Microsoft.CopilotStudio.Sync.CoreServicesClusterCategory clusterCategory)
        {
        }

        public Task<PvaComponentChangeSet> GetComponentsAsync(AuthoringOperationContextBase operationContext, string? changeToken, CancellationToken cancellationToken) => Task.FromResult(changeToken is null ? ChangeSet("token-1", components.Select(component => new BotComponentInsert(component)), bot) : ChangeSet(changeToken, []));

        public Task<PvaComponentChangeSet> SaveChangesAsync(AuthoringOperationContextBase operationContext, PvaComponentChangeSet pushChangeset, CancellationToken cancellationToken)
        {
            Saves.Add(pushChangeset);
            return Task.FromResult(ChangeSet("token-2", pushChangeset.BotComponentChanges));
        }
    }
}

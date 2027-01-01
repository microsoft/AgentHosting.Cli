using CoreCluster = Microsoft.Agents.Hosting.Cli.Core.Environments.CoreServicesClusterCategory;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;
using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.Platform.Content;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync;
using Microsoft.CopilotStudio.Sync.Dataverse;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class SyncConnectionAdapterCacheTests
{
    private sealed class StandaloneWorkflowWorkspace : IDisposable
    {
        public StandaloneWorkflowWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "ah-standalone-" + Guid.NewGuid().ToString("N"));

            var folder = Path.Combine(Root, "workflows", $"Flow-{Guid.NewGuid()}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "workflow.json"), "{\"properties\":{}}");
            File.WriteAllText(Path.Combine(folder, "metadata.yml"), "name: Flow\nstateCode: 1\n");
        }

        public string Root { get; }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private static CopilotEnvironmentContext Environment() => new()
    {
        EnvironmentId = "env-1",
        TenantId = "11111111-2222-3333-4444-555555555555",
        DataverseOrganization = new Uri("https://contoso.crm.dynamics.com/"),
    };

    private static SyncConnectionAdapter Create(RecordingConnectionManagementService connections, RecordingWorkflowActivationService workflows, StubConnectionCatalogClient? catalog = null, CoreCluster cluster = CoreCluster.Prod) =>
        CopilotTestFixtures.ConnectionAdapter(connections, workflows, catalogClient: catalog, cluster: cluster);

    private static BotDefinition ToolDefinition(string authMode) =>
        EndUserConnectionReferencesTests.Definition(EndUserConnectionReferencesTests.ConnectorTool(EndUserConnectionReferencesTests.Reference, authMode));

    private static bool IsCollection(DirectoryPath folder) => folder.ToString().Contains("/collection", StringComparison.Ordinal);

    private static TemporaryWorkspace ProjectWithCollection(string declaredDirectory) =>
        ProjectWithReferences($"componentCollections:\n  - schemaName: cr_collection\n    directory: {declaredDirectory}\n");

    private static TemporaryWorkspace ProjectWithReferences(string references)
    {
        var project = new TemporaryWorkspace(withProjectFile: false);
        project.AddFile(Path.Combine(".config", "agent.config.json"), "{}");
        project.AddFile(Path.Combine("agent", AgentConfigLocator.ProjectSettingsFileName), "schemaName: cr_agent\n");
        project.AddFile(Path.Combine("agent", AgentConfigLocator.ReferencesFileName), references);
        project.AddFile(Path.Combine("collection", AgentConfigLocator.CollectionProjectFileName), "schemaName: cr_collection\n");

        return project;
    }

    private static string WorkflowDefinition(params string[] references) =>
        $"{{\"properties\":{{\"connectionReferences\":{{{string.Join(",", references.Select(reference => $"\"{reference}\":{{\"api\":{{\"name\":\"shared_teams\"}},\"connection\":{{\"connectionReferenceLogicalName\":\"{reference}\"}}}}"))}}}}}}}";

    private static string WriteWorkflow(string workspaceRoot, string folderName, string[] listed, params string[] defined)
    {
        var folder = Directory.CreateDirectory(Path.Combine(workspaceRoot, WorkflowWorkspace.WorkflowsFolderName, folderName)).FullName;
        File.WriteAllText(Path.Combine(folder, WorkflowWorkspace.MetadataFileName), WorkflowMetadataFile.Write(new SyncDataverseClient.WorkflowMetadata { WorkflowId = Guid.NewGuid(), Name = "Flow", ConnectionReferences = [.. listed] }));
        File.WriteAllText(Path.Combine(folder, WorkflowWorkspace.DefinitionFileName), WorkflowDefinition(defined));

        return $"{WorkflowWorkspace.WorkflowsFolderName}/{folderName}/{WorkflowWorkspace.MetadataFileName}";
    }

    private static async Task<bool> EndUserCredentialsOnlyAsync(string workspaceDirectory, Func<DirectoryPath, DefinitionBase> definitionFor, params string[] workflowReferences)
    {
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = EndUserConnectionReferencesTests.Reference, ConnectorId = "shared_teams" });
        var workflows = new RecordingWorkflowActivationService();
        workflows.Workflows.Add(new WorkflowStatusView { WorkflowId = "wf-1", DisplayName = "Flow", ConnectionReferenceLogicalNames = [.. workflowReferences] });

        var snapshot = await CopilotTestFixtures.ConnectionAdapter(connections, workflows, new RecordingWorkspaceSynchronizer { DefinitionFor = definitionFor }).ReadConnectionsAsync(Environment(), workspaceDirectory, CancellationToken.None);

        return Assert.Single(snapshot.References).EndUserCredentialsOnly;
    }

    [Fact]
    public async Task ReadConnections_ForAStandaloneWorkflow_LeavesActivationUnknownRatherThanTrustingTheLocalFile()
    {
        var connections = new RecordingConnectionManagementService();
        var workflows = new RecordingWorkflowActivationService();
        workflows.Workflows.Add(new WorkflowStatusView { WorkflowId = "wf-1", DisplayName = "Cloned Flow", State = WorkflowState.Activated, CanEnable = true });

        using var workspace = new StandaloneWorkflowWorkspace();

        var snapshot = await Create(connections, workflows).ReadConnectionsAsync(Environment(), workspace.Root, CancellationToken.None);

        Assert.Null(Assert.Single(snapshot.Workflows).IsActivatedLocally);
    }

    [Fact]
    public async Task ReadConnections_ForAnAgentWorkspace_StillReportsTheRecordedActivation()
    {
        var connections = new RecordingConnectionManagementService();
        var workflows = new RecordingWorkflowActivationService();
        workflows.Workflows.Add(new WorkflowStatusView { WorkflowId = "wf-1", DisplayName = "Agent Flow", State = WorkflowState.Activated, CanEnable = true });

        var snapshot = await Create(connections, workflows).ReadConnectionsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-cache"), CancellationToken.None);

        Assert.True(Assert.Single(snapshot.Workflows).IsActivatedLocally);
    }

    [Fact]
    public async Task ReadConnections_WritesTheFreshViewsIntoTheLibraryCache()
    {
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_teams", ConnectorId = "shared_teams", BoundConnectionId = "conn-1", BoundConnectionExists = true });

        await Create(connections, new RecordingWorkflowActivationService()).ReadConnectionsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-cache"), CancellationToken.None);

        Assert.Equal(1, connections.WriteConnectionsCacheCalls);
        Assert.Equal(["cr_teams"], connections.CachedViews.Select(view => view.ConnectionReferenceLogicalName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadConnections_MarksOnlyTheReferencesEndUsersConnect(bool usedByWorkflow)
    {
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = EndUserConnectionReferencesTests.Reference, ConnectorId = "shared_teams" });
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_agent.cr.shared_sql", ConnectorId = "shared_sql" });
        var workflows = new RecordingWorkflowActivationService();
        if (usedByWorkflow)
        {
            workflows.Workflows.Add(new WorkflowStatusView { WorkflowId = "wf-1", DisplayName = "Flow", ConnectionReferenceLogicalNames = [EndUserConnectionReferencesTests.Reference] });
        }
        var synchronizer = new RecordingWorkspaceSynchronizer { DefinitionReturns = EndUserConnectionReferencesTests.Definition(EndUserConnectionReferencesTests.ConnectorTool(EndUserConnectionReferencesTests.Reference, "Invoker"), EndUserConnectionReferencesTests.ConnectorTool("cr_agent.cr.shared_sql", "Maker")) };

        var snapshot = await CopilotTestFixtures.ConnectionAdapter(connections, workflows, synchronizer).ReadConnectionsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-cache"), CancellationToken.None);

        Assert.Equal([("cr_agent.cr.shared_sql", false), (EndUserConnectionReferencesTests.Reference, !usedByWorkflow)], snapshot.References.Select(reference => (reference.LogicalName, reference.EndUserCredentialsOnly)));
    }

    [Fact]
    public async Task ReadConnections_AReferenceAWorkflowDefinitionUsesIsNotMarkedWhenTheWorkflowMetadataOmitsIt()
    {
        using var workspace = new TemporaryWorkspace();
        WorkflowFixtures.Write(workspace.Root, "Flow", definition: WorkflowDefinition(EndUserConnectionReferencesTests.Reference));

        Assert.False(await EndUserCredentialsOnlyAsync(workspace.Root, _ => ToolDefinition("Invoker"), "cr_agent.cr.shared_old"));
    }

    [Theory]
    [InlineData("backup", false, true)]
    [InlineData("Flow-00000000-0000-0000-0000-000000000001/backup", false, true)]
    [InlineData("Flow", true, false)]
    public async Task ReadConnections_OnlyAWorkflowADeployPushesUsesAReference(string folder, bool withMetadata, bool marked)
    {
        using var workspace = new TemporaryWorkspace();
        WriteWorkflow(workspace.Root, "Flow-00000000-0000-0000-0000-000000000001", []);
        if (withMetadata)
        {
            WriteWorkflow(workspace.Root, folder, [], EndUserConnectionReferencesTests.Reference);
        }
        else
        {
            workspace.AddFile(Path.Combine(WorkflowWorkspace.WorkflowsFolderName, folder, WorkflowWorkspace.DefinitionFileName), WorkflowDefinition(EndUserConnectionReferencesTests.Reference));
        }

        Assert.Equal(marked, await EndUserCredentialsOnlyAsync(workspace.Root, _ => ToolDefinition("Invoker")));
    }

    [Fact]
    public async Task ReadConnections_AReferenceOnlyAComponentCollectionWorkflowsMetadataNamesIsNotMarked()
    {
        using var project = ProjectWithCollection("../collection/");
        WriteWorkflow(Path.Combine(project.Root, "collection"), $"Flow-{Guid.NewGuid()}", [EndUserConnectionReferencesTests.Reference]);

        Assert.False(await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), _ => ToolDefinition("Invoker")));
    }

    [Theory]
    [InlineData("agent", WorkflowWorkspace.DefinitionFileName)]
    [InlineData("agent", WorkflowWorkspace.MetadataFileName)]
    [InlineData("collection", WorkflowWorkspace.DefinitionFileName)]
    [InlineData("collection", WorkflowWorkspace.MetadataFileName)]
    public async Task ReadConnections_AReferenceIsNotMarkedWhenAWorkflowFileCannotBeRead(string workspaceFolder, string fileName)
    {
        using var project = ProjectWithCollection("../collection/");
        var folderName = $"Flow-{Guid.NewGuid()}";
        WriteWorkflow(Path.Combine(project.Root, workspaceFolder), folderName, []);
        using var held = new FileStream(Path.Combine(project.Root, workspaceFolder, WorkflowWorkspace.WorkflowsFolderName, folderName, fileName), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.False(await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), _ => ToolDefinition("Invoker")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadConnections_AWorkflowCanBeEnabledOnlyOnceEveryReferenceItsDefinitionUsesIsBound(bool definitionOnlyReferenceBound)
    {
        using var workspace = new TemporaryWorkspace();
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_old", ConnectorId = "shared_teams", BoundConnectionId = "conn-1", BoundConnectionExists = true });
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_shared", ConnectorId = "shared_teams", BoundConnectionId = definitionOnlyReferenceBound ? "conn-2" : string.Empty, BoundConnectionExists = definitionOnlyReferenceBound });
        var workflows = new RecordingWorkflowActivationService();
        workflows.Workflows.Add(new WorkflowStatusView { WorkflowId = "wf-1", DisplayName = "Flow", FilePath = WriteWorkflow(workspace.Root, $"Flow-{Guid.NewGuid()}", ["cr_old"], "cr_old", "cr_shared"), ConnectionReferenceLogicalNames = ["cr_old"], CanEnable = true });

        var workflow = Assert.Single((await Create(connections, workflows).ReadConnectionsAsync(Environment(), workspace.Root, CancellationToken.None)).Workflows);

        Assert.Equal(["cr_old", "cr_shared"], workflow.ConnectionReferences);
        Assert.Equal(definitionOnlyReferenceBound, workflow.CanEnable);
    }

    [Theory]
    [InlineData("Maker", false)]
    [InlineData("Invoker", true)]
    public async Task ReadConnections_AReferenceIsMarkedOnlyWhenTheComponentCollectionsAlsoRunItWithEndUserCredentials(string collectionAuthMode, bool marked)
    {
        using var project = ProjectWithCollection("../collection/");

        Assert.Equal(marked, await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), folder => ToolDefinition(IsCollection(folder) ? collectionAuthMode : "Invoker")));
    }

    [Fact]
    public async Task ReadConnections_AReferenceIsNotMarkedWhenAComponentCollectionCannotBeRead()
    {
        using var project = ProjectWithCollection("../collection/");

        Assert.False(await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), folder => IsCollection(folder) ? throw new IOException("The collection is locked.") : ToolDefinition("Invoker")));
    }

    [Fact]
    public async Task ReadConnections_AReferenceIsNotMarkedWhenAComponentCollectionCannotBeFound()
    {
        using var project = ProjectWithCollection("../elsewhere/");

        Assert.False(await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), _ => ToolDefinition("Invoker")));
    }

    [Theory]
    [InlineData("componentCollections:\n  - schemaName: cr_installed\n")]
    [InlineData("componentCollections:\n  - schemaName: cr_collection\n    directory: ../collection/\n  - schemaName: cr_installed\n")]
    public async Task ReadConnections_AReferenceIsNotMarkedWhenAComponentCollectionIsReferencedOnlyByItsSchemaName(string references)
    {
        using var project = ProjectWithReferences(references);

        Assert.False(await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), _ => ToolDefinition("Invoker")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadConnections_AReferenceOnlyAComponentCollectionRunsWithEndUserCredentialsIsMarked(bool agentRunsAnotherReferenceWithEndUserCredentials)
    {
        using var project = ProjectWithCollection("../collection/");
        var agent = agentRunsAnotherReferenceWithEndUserCredentials ? EndUserConnectionReferencesTests.Definition(EndUserConnectionReferencesTests.ConnectorTool("cr_agent.cr.shared_sql", "Invoker")) : BotDefinition.Empty;

        Assert.True(await EndUserCredentialsOnlyAsync(Path.Combine(project.Root, "agent"), folder => IsCollection(folder) ? ToolDefinition("Invoker") : agent));
    }

    [Fact]
    public async Task ReadConnections_WhenTheCacheCannotBeWritten_FailsRatherThanEnablingAgainstStaleState()
    {
        var connections = new RecordingConnectionManagementService { WriteConnectionsCacheThrows = new IOException("cache locked") };
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_teams", ConnectorId = "shared_teams" });

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(connections, new RecordingWorkflowActivationService())
            .ReadConnectionsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-cache"), CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.ConnectionStateNotRecorded, failure.ErrorKind);
        Assert.Contains("cache locked", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadDeclaredConnectors_ReportsOnlyWhatTheWorkspaceDeclares()
    {
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_teams", ConnectorId = "shared_teams", IsDeclared = true });
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_stale", ConnectorId = "shared_sql", IsDeclared = false });

        var declared = await Create(connections, new RecordingWorkflowActivationService())
            .ReadDeclaredConnectorsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-declared"), CancellationToken.None);

        Assert.Equal(["shared_teams"], declared);
    }

    [Fact]
    public async Task ReadDeclaredConnectors_ReportsTheConnectorIdResolvedForTheTargetEnvironment()
    {
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_weather", ConnectorId = "/providers/Microsoft.PowerApps/apis/shared_target-5fweather", ConnectorName = "shared_target-5fweather", IsDeclared = true });

        var declared = await Create(connections, new RecordingWorkflowActivationService())
            .ReadDeclaredConnectorsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-declared"), CancellationToken.None);

        Assert.Equal(["/providers/Microsoft.PowerApps/apis/shared_target-5fweather"], declared);
    }

    [Fact]
    public async Task ReadDeclaredConnectors_DoesNotDiscoverConnectionsOrWriteTheCache()
    {
        var connections = new RecordingConnectionManagementService();
        connections.Views.Add(new AgentConnectionView { ConnectionReferenceLogicalName = "cr_teams", ConnectorId = "shared_teams", IsDeclared = true });
        var catalog = new StubConnectionCatalogClient();

        await Create(connections, new RecordingWorkflowActivationService(), catalog)
            .ReadDeclaredConnectorsAsync(Environment(), Path.Combine(Path.GetTempPath(), "ah-connection-declared"), CancellationToken.None);

        Assert.Equal(0, connections.WriteConnectionsCacheCalls);
        Assert.Empty(catalog.ConnectionLookups);
        Assert.All(connections.CatalogTokens, token => Assert.True(string.IsNullOrEmpty(token)));
    }

    [Fact]
    public async Task ListConnections_AConnectorTheServiceDoesNotKnowIsReportedAsNotFound()
    {
        var catalog = new StubConnectionCatalogClient { ConnectionsThrow = new InvalidOperationException("Connections request failed (404).") };

        var failure = await Assert.ThrowsAsync<ConnectorNotFoundException>(() => Create(new RecordingConnectionManagementService(), new RecordingWorkflowActivationService(), catalog)
            .ListConnectionsAsync(Environment(), "shared_typo", CancellationToken.None));

        Assert.Equal("shared_typo", failure.ConnectorInternalId);
        Assert.Equal("env-1", failure.EnvironmentId);
    }

    [Theory]
    [InlineData("Connections request failed (403).")]
    [InlineData("Connections request failed (429).")]
    [InlineData("Connections request failed (500).")]
    public async Task ListConnections_AServiceFailureIsNotReportedAsAnUnknownConnector(string message)
    {
        var catalog = new StubConnectionCatalogClient { ConnectionsThrow = new InvalidOperationException(message) };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Create(new RecordingConnectionManagementService(), new RecordingWorkflowActivationService(), catalog)
            .ListConnectionsAsync(Environment(), "shared_teams", CancellationToken.None));

        Assert.Equal(message, failure.Message);
    }

    [Fact]
    public async Task ListConnections_ATimeoutIsNotReportedAsAnUnknownConnector()
    {
        var catalog = new StubConnectionCatalogClient { ConnectionsThrow = new TimeoutException("Connections request timed out after 30s.") };

        await Assert.ThrowsAsync<TimeoutException>(() => Create(new RecordingConnectionManagementService(), new RecordingWorkflowActivationService(), catalog)
            .ListConnectionsAsync(Environment(), "shared_teams", CancellationToken.None));
    }
}

internal sealed class StubConnectionCatalogClient : IConnectionCatalogClient
{
    public List<string> ConnectionLookups { get; } = [];

    public Exception? ConnectionsThrow { get; init; }

    public Task<IReadOnlyList<ConnectionInstance>> ListConnectionsAsync(PowerAppsContext context, string connectorName, CancellationToken cancellationToken)
    {
        ConnectionLookups.Add(connectorName);

        return ConnectionsThrow is not null
            ? Task.FromException<IReadOnlyList<ConnectionInstance>>(ConnectionsThrow)
            : Task.FromResult<IReadOnlyList<ConnectionInstance>>([]);
    }

    public Task<IReadOnlyList<ConnectorInfo>> ListConnectorsAsync(PowerAppsContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ConnectorInfo>>([]);
}

internal sealed class RecordingConnectionManagementService : IConnectionManagementService
{
    public List<AgentConnectionView> Views { get; } = [];

    public List<AgentConnectionView> CachedViews { get; } = [];

    public int WriteConnectionsCacheCalls { get; private set; }

    public Exception? WriteConnectionsCacheThrows { get; init; }

    public List<string?> CatalogTokens { get; } = [];

    public List<CoreServicesClusterCategory> CatalogClusters { get; } = [];

    public Task<IReadOnlyList<AgentConnectionView>> GetAgentConnectionViewsAsync(DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, PowerAppsContext catalogContext, CancellationToken cancellationToken)
    {
        CatalogTokens.Add(catalogContext?.AccessToken);
        CatalogClusters.Add(catalogContext?.ClusterCategory ?? default);

        return Task.FromResult<IReadOnlyList<AgentConnectionView>>(Views);
    }

    public Task<IReadOnlyList<AgentConnectionView>> ApplyConnectionBindingsAsync(DirectoryPath workspaceFolder, DefinitionBase definition, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, PowerAppsContext catalogContext, IReadOnlyList<ConnectionBindingRequest> bindings, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AgentConnectionView>>(Views);

    public void WriteConnectionsCache(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views)
    {
        WriteConnectionsCacheCalls++;

        if (WriteConnectionsCacheThrows is not null)
        {
            throw WriteConnectionsCacheThrows;
        }

        CachedViews.AddRange(views);
    }

    public long GetConnectionsCacheGeneration(DirectoryPath workspaceFolder) => 0;

    public bool TryWriteConnectionsCache(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views, long expectedGeneration) => true;

    public Task<DeclareConnectionReferencesResult> DeclareConnectionReferencesAsync(DirectoryPath workspaceFolder, DefinitionBase definition, IReadOnlyList<string> logicalNames, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken) =>
        Task.FromResult(new DeclareConnectionReferencesResult());

    public Task<string> CreateConnectionReferenceForConnectorAsync(DirectoryPath workspaceFolder, DefinitionBase definition, string connectorInternalId, CancellationToken cancellationToken) =>
        Task.FromResult(string.Empty);

    public Task<IReadOnlyList<AgentConnectionView>> ManageDeploymentConnectionsAsync(DirectoryPath workspaceFolder, DefinitionBase definition, AuthoringOperationContextBase operationContext, AgentSyncInfo syncInfo, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, PowerAppsContext catalogContext, IReadOnlyList<ConnectionBindingRequest> bindings, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AgentConnectionView>>(Views);

    public Task<ConnectionReferenceRemovalResult> RemoveConnectionReferenceAsync(DirectoryPath workspaceFolder, DefinitionBase definition, string logicalName, bool confirmed, CancellationToken cancellationToken) =>
        Task.FromResult(RemovalReturns);

    public ConnectionReferenceRemovalResult RemovalReturns { get; init; } = new();

    public ConnectionsCacheFile? ReadConnectionsCache(DirectoryPath workspaceFolder) => null;
}

internal sealed class RecordingWorkflowActivationService : IWorkflowActivationService
{
    public List<WorkflowStatusView> Workflows { get; } = [];

    public IReadOnlyList<WorkflowStatusView> GetWorkflowStatusViews(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views) => Workflows;

    public Task<WorkflowActivationResult> SetWorkflowActivationsAsync(DirectoryPath workspaceFolder, IReadOnlyList<WorkflowActivationRequest> requests, ISyncDataverseClient dataverseClient, CancellationToken cancellationToken) =>
        Task.FromResult(new WorkflowActivationResult { Succeeded = true });
}

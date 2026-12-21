using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync;

namespace Microsoft.Agents.Hosting.Cli.Tests.E2EHarness;

public sealed class FixtureCopiesTests : IDisposable
{
    private const string SourceConnectorId = "a1ac675b-8b84-416e-9450-add1b0db8624";
    private const string SourceConnectorName = "cre98_5Fweather-20agent-202";

    private static readonly string EnvironmentSuffix = CustomConnectorInternalId.ConformingSuffixOf(SourceConnectorName, "Weather Agent 2", "shared_cre98-5fweather-20agent-202-5f2c520b622e718fe6")!;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "msagent-fixture-copies-" + Guid.NewGuid().ToString("N"));

    public FixtureCopiesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void CopyWorkflow_WritesTheWorkflowStraightIntoItsOwnFolderUnderItsNewIdentity()
    {
        var source = Fixture();
        var destination = Path.Combine(_root, "copy");
        var workflowId = Guid.NewGuid();
        var folderName = WorkflowWorkspace.FolderNameFor("Payroll: approvals", workflowId);

        FixtureCopies.CopyWorkflow(source, destination, "Payroll: approvals", workflowId, keepLocalState: false);

        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(destination, WorkflowWorkspace.WorkflowsFolderName)));
        Assert.Equal(folderName, Path.GetFileName(folder));
        Assert.Equal(
            [$"workflowId: {workflowId}", "name: 'Payroll: approvals'", "stateCode: 1", $"jsonFileName: {WorkflowWorkspace.WorkflowsFolderName}/{folderName}/{WorkflowWorkspace.DefinitionFileName}"],
            File.ReadAllLines(Path.Combine(folder, WorkflowWorkspace.MetadataFileName)));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(folder, WorkflowWorkspace.DefinitionFileName)));
        Assert.True(File.Exists(Path.Combine(destination, "infrastructure", "connections", "cr_teams.sync.yaml")));
        Assert.False(Directory.Exists(Path.Combine(destination, ".config")));
        Assert.False(Directory.Exists(Path.Combine(destination, ".mcs")));
        Assert.True(Directory.Exists(Path.Combine(source, WorkflowWorkspace.WorkflowsFolderName, "Fixture-0001")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyTree_CopiesEveryFolderAndKeepsLocalStateOnlyWhenAsked(bool keepLocalState)
    {
        var destination = Path.Combine(_root, "tree");

        FixtureCopies.CopyTree(Fixture(), destination, keepLocalState);

        Assert.True(Directory.Exists(Path.Combine(destination, "knowledge", "files")));
        Assert.True(File.Exists(Path.Combine(destination, WorkflowWorkspace.WorkflowsFolderName, "Fixture-0001", WorkflowWorkspace.DefinitionFileName)));
        Assert.Equal(keepLocalState, File.Exists(Path.Combine(destination, ".config", "agent.config.json")));
        Assert.Equal(keepLocalState, File.Exists(Path.Combine(destination, ".mcs", "cache.json")));
    }

    [Fact]
    public void CopyTree_RefusesAMissingFixture() =>
        Assert.Throws<E2EException>(() => FixtureCopies.CopyTree(Path.Combine(_root, "missing"), Path.Combine(_root, "copy"), keepLocalState: true));

    [Fact]
    public void CopyTree_WithoutLocalState_KeepsTheLocalStateOfANestedWorkspace()
    {
        var source = Fixture();
        Directory.CreateDirectory(Path.Combine(source, "Agent", ".mcs"));
        File.WriteAllText(Path.Combine(source, "Agent", ".mcs", "conn.json"), "{}");
        var destination = Path.Combine(_root, "tree");

        FixtureCopies.CopyTree(source, destination, keepLocalState: false);

        Assert.True(File.Exists(Path.Combine(destination, "Agent", ".mcs", "conn.json")));
        Assert.False(Directory.Exists(Path.Combine(destination, ".mcs")));
    }

    [Fact]
    public void CopyDirectory_SkipsTheExcludedNamesAtEveryDepth()
    {
        var source = Fixture();
        Directory.CreateDirectory(Path.Combine(source, "Agent", ".mcs"));
        File.WriteAllText(Path.Combine(source, "Agent", ".mcs", "conn.json"), "{}");
        var destination = Path.Combine(_root, "tree");

        FileTree.CopyDirectory(source, destination, [".mcs"]);

        Assert.False(Directory.Exists(Path.Combine(destination, ".mcs")));
        Assert.False(Directory.Exists(Path.Combine(destination, "Agent", ".mcs")));
        Assert.True(Directory.Exists(Path.Combine(destination, "Agent")));
        Assert.True(File.Exists(Path.Combine(destination, ".config", "agent.config.json")));
    }

    [Theory]
    [InlineData("Weather Agent 2", "Weather Agent 2")]
    [InlineData("Weather: Agent/2 (forecasts and alerts)", "Weather  Agent 2  forec")]
    public void CopyAgent_GivesEachConnectorAnIdentityOfItsOwnAndPointsTheCopyAtIt(string displayName, string displayNameStem)
    {
        var source = ConnectorWorkspace(displayName, out var sourceInternalId);
        var sourceFiles = TreeSnapshot.Take(source);
        var destination = Path.Combine(_root, "copy");

        var connectorId = Assert.Single(FixtureCopies.CopyAgent(source, destination, keepLocalState: true));

        var marker = Guid.Parse(connectorId).ToString("N")[..6];
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(destination, CustomConnectorLayout.FolderName)));
        var metadata = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, CustomConnectorLayout.MetadataFileName)))!.AsObject();
        var name = metadata["name"]!.GetValue<string>();
        var copyDisplayName = metadata["displayname"]!.GetValue<string>();
        var internalId = metadata["connectorinternalid"]!.GetValue<string>();
        var definition = metadata["openapidefinition"]!.GetValue<string>();
        Assert.NotEqual(SourceConnectorId, connectorId);
        Assert.Equal(connectorId, metadata["connectorid"]!.GetValue<string>());
        Assert.Equal(SourceConnectorName + marker, name);
        Assert.Equal($"{displayNameStem} {marker}", copyDisplayName);
        Assert.Equal(EnvironmentSuffix, CustomConnectorInternalId.ConformingSuffixOf(name, copyDisplayName, internalId));
        Assert.Equal($"{name}-{connectorId}", Path.GetFileName(folder));
        Assert.Equal($"{CustomConnectorLayout.FolderName}/{name}-{connectorId}/openapidefinition.json", definition);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(destination, definition)));
        Assert.Equal("Answers weather questions.", metadata["description"]!.GetValue<string>());
        Assert.Equal(2806550, metadata["versionnumber"]!.GetValue<int>());
        Assert.Equal(
            $"connectionReferences:\n  - connectionReferenceLogicalName: ahe2e_MCSClassicAgent.{sourceInternalId}.c712\n    connectorId: /providers/Microsoft.PowerApps/apis/{internalId}\n",
            File.ReadAllText(Path.Combine(destination, "connectionreferences.mcs.yml")));
        Assert.Equal(File.ReadAllText(Path.Combine(source, ".mcs", "botdefinition.json")), File.ReadAllText(Path.Combine(destination, ".mcs", "botdefinition.json")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, CustomConnectorLayout.FolderName, $"{SourceConnectorName}-{SourceConnectorId}", "iconblob.png")), File.ReadAllBytes(Path.Combine(folder, "iconblob.png")));
        Assert.Empty(TreeSnapshot.Take(source).DifferencesFrom(sourceFiles));
    }

    [Fact]
    public void CopyAgent_RefusesAConnectorWhoseInternalIdIsNotDerivedFromItsNamesAndCopiesNothing()
    {
        var source = ConnectorWorkspace("Weather Agent 2", out var sourceInternalId);
        var metadataPath = Directory.GetFiles(source, CustomConnectorLayout.MetadataFileName, SearchOption.AllDirectories).Single();
        File.WriteAllText(metadataPath, File.ReadAllText(metadataPath).Replace(sourceInternalId, "shared_unrelated-5f0123456789abcdef", StringComparison.Ordinal));
        var destination = Path.Combine(_root, "copy");

        Assert.Throws<E2EException>(() => FixtureCopies.CopyAgent(source, destination, keepLocalState: true));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void CopyAgent_CopiesAWorkspaceWithoutConnectorsAsItIs()
    {
        var source = Fixture();
        var destination = Path.Combine(_root, "copy");

        Assert.Empty(FixtureCopies.CopyAgent(source, destination, keepLocalState: true));
        Assert.Empty(TreeSnapshot.Take(destination).DifferencesFrom(TreeSnapshot.Take(source)));
    }

    [Fact]
    public void ClassicAgent_RebrandsTheCopyAndReportsTheConnectorIdentityItWasGiven()
    {
        var fixture = ConnectorWorkspace("Weather Agent 2", out var sourceInternalId);

        var copy = new Workspaces(Path.GetDirectoryName(fixture)!, Path.Combine(_root, "ws"), new E2EConfig(), "test").ClassicAgent("MA-22");

        var connectorId = Assert.Single(copy.ConnectorIds);
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(copy.ProjectDirectory, CustomConnectorLayout.FolderName)));
        var internalId = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, CustomConnectorLayout.MetadataFileName)))!["connectorinternalid"]!.GetValue<string>();
        Assert.NotEqual(SourceConnectorId, connectorId);
        Assert.EndsWith($"-{connectorId}", folder, StringComparison.Ordinal);
        Assert.Equal(
            $"connectionReferences:\n  - connectionReferenceLogicalName: ahe2e_{copy.AgentName}.{sourceInternalId}.c712\n    connectorId: /providers/Microsoft.PowerApps/apis/{internalId}\n",
            File.ReadAllText(Path.Combine(copy.ProjectDirectory, "connectionreferences.mcs.yml")));
    }

    private string ConnectorWorkspace(string displayName, out string internalId)
    {
        var workspace = Path.Combine(_root, "fixtures", "MCSClassicAgent");
        var folderName = $"{SourceConnectorName}-{SourceConnectorId}";
        var folder = Path.Combine(workspace, CustomConnectorLayout.FolderName, folderName);
        internalId = CustomConnectorInternalId.Derive(SourceConnectorName, displayName, EnvironmentSuffix);

        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.Combine(workspace, ".mcs"));
        File.WriteAllText(
            Path.Combine(folder, CustomConnectorLayout.MetadataFileName),
            $$"""
            {
              "connectorid": "{{SourceConnectorId}}",
              "name": "{{SourceConnectorName}}",
              "displayname": "{{displayName}}",
              "description": "Answers weather questions.",
              "connectorinternalid": "{{internalId}}",
              "openapidefinition": "connectors/{{folderName}}/openapidefinition.json",
              "iconblob": "connectors/{{folderName}}/iconblob.png",
              "versionnumber": 2806550
            }
            """,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllText(Path.Combine(folder, "openapidefinition.json"), "{}");
        File.WriteAllBytes(Path.Combine(folder, "iconblob.png"), [0x89, .. "PNG"u8, 0xFF, .. Encoding.ASCII.GetBytes($"/apis/{internalId}")]);
        File.WriteAllText(Path.Combine(workspace, "connectionreferences.mcs.yml"), $"connectionReferences:\n  - connectionReferenceLogicalName: ahe2e_MCSClassicAgent.{internalId}.c712\n    connectorId: /providers/Microsoft.PowerApps/APIS/{internalId.ToUpperInvariant()}\n");
        File.WriteAllText(Path.Combine(workspace, ".mcs", "botdefinition.json"), $"{{\"connectorId\":\"/providers/Microsoft.PowerApps/apis/{internalId}\"}}");

        return workspace;
    }

    private string Fixture()
    {
        var source = Path.Combine(_root, "fixture");
        var folder = Path.Combine(source, WorkflowWorkspace.WorkflowsFolderName, "Fixture-0001");

        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.Combine(source, "knowledge", "files"));
        Directory.CreateDirectory(Path.Combine(source, "infrastructure", "connections"));
        Directory.CreateDirectory(Path.Combine(source, ".config"));
        Directory.CreateDirectory(Path.Combine(source, ".mcs"));
        File.WriteAllLines(Path.Combine(folder, WorkflowWorkspace.MetadataFileName), ["workflowId: 00000000-0000-0000-0000-000000000001", "name: Fixture", "stateCode: 1", $"jsonFileName: {WorkflowWorkspace.WorkflowsFolderName}/Fixture-0001/{WorkflowWorkspace.DefinitionFileName}"]);
        File.WriteAllText(Path.Combine(folder, WorkflowWorkspace.DefinitionFileName), "{}");
        File.WriteAllText(Path.Combine(source, "infrastructure", "connections", "cr_teams.sync.yaml"), "connectionReferences: []");
        File.WriteAllText(Path.Combine(source, ".config", "agent.config.json"), "{}");
        File.WriteAllText(Path.Combine(source, ".mcs", "cache.json"), "{}");

        return source;
    }
}

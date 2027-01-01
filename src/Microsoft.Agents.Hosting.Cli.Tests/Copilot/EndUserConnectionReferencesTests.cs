using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.Agents.ObjectModel;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class EndUserConnectionReferencesTests
{
    internal const string Reference = "cr_agent.cr.shared_teams";

    internal static string ConnectorTool(string reference, string? authMode) =>
        $"kind: ConnectorTool\n{(authMode is null ? string.Empty : $"authMode: {authMode}\n")}connectionReference: {reference}\nconnectorId: /providers/Microsoft.PowerApps/apis/shared_teams\noperationId: GetSection\n";

    internal static BotDefinition Definition(params string[] dialogs) =>
        new(components: dialogs.Select((dialog, index) => new DialogComponent(schemaName: $"cr_agent.tool.Tool{index}", id: Guid.NewGuid(), dialog: (DialogBase)CodeSerializer.Deserialize<BotElement>(dialog)!)));

    private static IReadOnlySet<string> Find(BotElement definition, params string[] otherUses) => new EndUserConnectionReferences().Add(definition).AddOtherUses(otherUses).Names;

    private static KnowledgeSourceComponent Knowledge(string source) =>
        new(schemaName: "cr_agent.knowledge.Search", id: Guid.NewGuid(), configuration: (KnowledgeSourceConfiguration)CodeSerializer.Deserialize<BotElement>($"kind: KnowledgeSourceConfiguration\nsource:\n{source}")!);

    private static ConnectionReference Declaration(string reference, Guid record) =>
        new ConnectionReference.Builder { Id = new ConnectionReferenceId(record), ConnectionReferenceLogicalName = reference }.Build();

    private static BotDefinition WithRecordConsumer(Guid record, bool authenticationProvider, ConnectionReference declaration)
    {
        var definition = Definition(ConnectorTool(Reference, "Invoker"));

        return authenticationProvider
            ? new BotDefinition(entity: new BotEntity.Builder { ProviderConnectionReferenceId = new ConnectionReferenceId(record) }.Build(), components: definition.Components, connectionReferences: [declaration])
            : new BotDefinition(components: definition.Components, connectionReferences: [declaration], dataverseTableSearchs: [new DataverseTableSearch.Builder { ConnectionReference = new ConnectionReferenceId(record) }.Build()]);
    }

    private static string TaskDialog(string reference, string? mode) =>
        $"kind: TaskDialog\nmodelDisplayName: Get a section\naction:\n  kind: InvokeConnectorTaskAction\n  connectionReference: {reference}\n{(mode is null ? string.Empty : $"  connectionProperties:\n    mode: {mode}\n")}  operationId: GetSection\n";

    private static string Topic(string reference, string? mode) =>
        $"kind: AdaptiveDialog\nbeginDialog:\n  kind: OnRecognizedIntent\n  id: main\n  intent: {{}}\n  actions:\n    - kind: InvokeConnectorAction\n      id: getSection\n      connectionReference: {reference}\n{(mode is null ? string.Empty : $"      connectionProperties:\n        mode: {mode}\n")}      operationId: GetSection\n";

    [Theory]
    [InlineData("Invoker", true)]
    [InlineData("Maker", false)]
    [InlineData(null, false)]
    [InlineData("Agent", false)]
    [InlineData("Someday", false)]
    public void Find_AConnectorToolCountsOnlyWhenItRunsWithEndUserCredentials(string? authMode, bool found)
    {
        string[] expected = found ? [Reference] : [];

        Assert.Equal(expected, Find(Definition(ConnectorTool(Reference, authMode))));
    }

    [Theory]
    [InlineData("Invoker", true)]
    [InlineData("Maker", false)]
    [InlineData(null, false)]
    public void Find_AClassicConnectorActionCountsOnlyWhenItRunsWithEndUserCredentials(string? mode, bool found)
    {
        string[] expected = found ? [Reference] : [];

        Assert.Equal(expected, Find(Definition(TaskDialog(Reference, mode))));
    }

    [Theory]
    [InlineData("Invoker", true)]
    [InlineData(null, false)]
    public void Find_ATopicConnectorNodeCountsOnlyWhenItRunsWithEndUserCredentials(string? mode, bool found)
    {
        string[] expected = found ? [Reference] : [];

        Assert.Equal(expected, Find(Definition(Topic(Reference, mode))));
    }

    [Fact]
    public void Find_EveryComponentRunningWithEndUserCredentialsKeepsTheReference()
    {
        Assert.Equal([Reference], Find(Definition(ConnectorTool(Reference, "Invoker"), TaskDialog(Reference, "Invoker"), Topic(Reference, "Invoker"))));
    }

    [Fact]
    public void Find_OneComponentUsingMakerCredentialsUnderAnyCasingDropsTheReference()
    {
        Assert.Empty(Find(Definition(ConnectorTool(Reference, "Invoker"), ConnectorTool(Reference.ToUpperInvariant(), "Maker"))));
    }

    [Fact]
    public void Find_AnAgentToolRunningWithEndUserCredentialsStillDropsTheReference()
    {
        Assert.Empty(Find(Definition(ConnectorTool(Reference, "Invoker"), $"kind: AgentToAgentTool\nauthMode: Invoker\nconnectionReference: {Reference}\n")));
    }

    [Theory]
    [InlineData("  kind: AzureAISearchSource\n  connectionReference: " + Reference + "\n")]
    [InlineData("  kind: DataverseStructuredSearchSource\n  skillConfiguration: cr_agent.search\n  connectionReference: " + Reference + "\n")]
    public void Find_AKnowledgeSourceSharingTheReferenceDropsIt(string source)
    {
        var definition = Definition(ConnectorTool(Reference, "Invoker"));

        Assert.Empty(Find(new BotDefinition(components: [.. definition.Components, Knowledge(source)])));
    }

    [Fact]
    public void Find_ADataverseTableSearchSharingTheReferenceDropsIt()
    {
        var definition = Definition(ConnectorTool(Reference, "Invoker"));

        Assert.Empty(Find(new BotDefinition(components: definition.Components, dataverseTableSearchs: [new DataverseTableSearch.Builder { ConnectionReferenceLogicalName = Reference }.Build()])));
    }

    [Fact]
    public void Find_TheDeclarationOfTheReferenceIsNotAUse()
    {
        var definition = Definition(ConnectorTool(Reference, "Invoker"));

        Assert.Equal([Reference], Find(new BotDefinition(components: definition.Components, connectionReferences: [new ConnectionReference.Builder { ConnectionReferenceLogicalName = Reference }.Build()])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Find_AComponentNamingOnlyTheReferenceRecordDropsTheReference(bool authenticationProvider)
    {
        var record = Guid.NewGuid();

        Assert.Empty(Find(WithRecordConsumer(record, authenticationProvider, Declaration(Reference, record))));
    }

    [Fact]
    public void Find_AComponentNamingAnotherReferenceRecordKeepsTheReference()
    {
        var record = Guid.NewGuid();

        Assert.Equal([Reference], Find(WithRecordConsumer(record, authenticationProvider: false, Declaration("cr_agent.cr.shared_sql", record))));
    }

    [Fact]
    public void Find_AComponentNamingAReferenceRecordNothingDeclaresKeepsNoReference()
    {
        Assert.Empty(Find(WithRecordConsumer(Guid.NewGuid(), authenticationProvider: false, Declaration(Reference, Guid.NewGuid()))));
    }

    [Fact]
    public void Add_AComponentCollectionUsingMakerCredentialsDropsTheReference()
    {
        Assert.Empty(new EndUserConnectionReferences().Add(Definition(ConnectorTool(Reference, "Invoker"))).Add(Definition(ConnectorTool(Reference, "Maker"))).Names);
    }

    [Fact]
    public void Find_AReferenceAWorkflowUsesUnderAnyCasingIsDropped()
    {
        Assert.Empty(Find(Definition(ConnectorTool(Reference, "Invoker")), Reference.ToUpperInvariant()));
    }
}

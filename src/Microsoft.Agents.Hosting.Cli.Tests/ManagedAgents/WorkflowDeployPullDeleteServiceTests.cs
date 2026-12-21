using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Tests.Copilot;
using Microsoft.CopilotStudio.Sync;

namespace Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

public sealed class WorkflowDeployServiceTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = new(withProjectFile: false);
    private readonly FakeWorkflowStorePort _store = new();
    private readonly FakeWorkflowValidationPort _validation = new();
    private readonly FakeConnectionPort _connections = new();
    private readonly FakeCopilotFileSystem _fileSystem = new();
    private readonly JsonAgentConfigStore _config = ManagedAgentFixtures.Store();

    public void Dispose() => _workspace.Dispose();

    private WorkflowStateCache States() => ManagedAgentFixtures.WorkflowStates(_fileSystem);

    private WorkflowDeployService Service(string secondOrganization = CopilotTestFixtures.DataverseOrganization) => new(
        new WorkflowProjectResolver(ManagedAgentFixtures.AgentResolver(_config), new AgentConfigLocator(), ManagedAgentFixtures.Resolver(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization), EnvironmentFixtures.Environment("env-2", instanceUrl: secondOrganization)), new FakeWorkflowWorkspacePort()),
        _config,
        _config,
        _store,
        _validation,
        ManagedAgentFixtures.ActivationPass(_connections, States()),
        States(),
        ManagedAgentFixtures.Principals(),
        new FixedClock(ManagedAgentFixtures.Now));

    private Guid Register(bool activated = true, bool withDeployment = true)
    {
        var workflowId = WorkflowFixtures.Write(_workspace.Root, "WF Hook 2", activated);

        _config.Add(_workspace.Root, WorkflowFixtures.Record(workflowId: workflowId.ToString()));
        if (withDeployment)
        {
            ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment());
        }

        return workflowId;
    }

    private ManagedAgentDeployRequest Request(bool publish = false, bool overwrite = false, string? schemaName = null) => new()
    {
        Project = _workspace.Root,
        AgentId = "wf-1",
        DeploymentName = "devwf",
        Publish = publish,
        Overwrite = overwrite,
        SchemaName = schemaName,
    };

    [Fact]
    public async Task TheFirstDeployCreatesTheCloudWorkflow()
    {
        var workflowId = Register();

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal("create", result.Action);
        Assert.True(result.TargetAgentCreated);
        Assert.Equal(workflowId.ToString(), result.McsWorkflowId);
        Assert.Equal(AgentTypes.McsWorkflow, result.AgentType);
        Assert.Contains($"upsert:{workflowId}", _store.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RejectedValidationStopsBeforeUploadActivationCacheInvalidationAndHistory(bool publish, bool overwrite)
    {
        var workflowId = Register();
        States().Write(_workspace.Root, "env-1", new Dictionary<string, int> { [workflowId.ToString()] = 1 });
        var configPath = new AgentConfigLocator().ConfigFilePath(_workspace.Root);
        var before = File.ReadAllText(configPath);
        var failure = WorkflowValidationException.Rejected("The designer graph exceeds the supported nesting limit.");
        _validation.OnValidate = (_, _, _) => Task.FromException(failure);

        var actual = await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Service().DeployAsync(Request(publish: publish, overwrite: overwrite), CancellationToken.None));

        Assert.Same(failure, actual);
        Assert.Single(_validation.Calls);
        Assert.DoesNotContain(_store.Calls, call => call.StartsWith("upsert:", StringComparison.Ordinal));
        Assert.Empty(_store.Cloud);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Equal(1, States().Read(_workspace.Root, "env-1")[workflowId.ToString()]);
        Assert.Equal(before, File.ReadAllText(configPath));
    }

    [Fact]
    public async Task UnavailableValidationCannotBeTreatedAsSuccess()
    {
        Register();
        _validation.OnValidate = (_, _, _) => Task.FromException(
            WorkflowValidationException.Unavailable("The service returned no validity verdict."));

        await Assert.ThrowsAsync<WorkflowValidationException>(() =>
            Service().DeployAsync(Request(overwrite: true), CancellationToken.None));

        Assert.Empty(_store.Cloud);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Null(Assert.Single(((IAgentDeploymentRegistry)_config).List(_workspace.Root)).LastDeployedTime);
    }

    [Fact]
    public async Task SuccessfulValidationPrecedesUploadAndUsesTheSelectedDeployment()
    {
        Register();
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root,
            WorkflowFixtures.Deployment(deploymentName: "testwf", deploymentId: "dep-2", environmentId: "env-2"));
        _validation.OnValidate = (environment, workspaceRoot, _) =>
        {
            Assert.Equal("env-2", environment.EnvironmentId);
            Assert.Equal(_workspace.Root, workspaceRoot);
            Assert.NotNull(environment.Context);
            Assert.NotNull(environment.ResourcePrincipal);
            Assert.True(environment.DataverseIdentityVerified);
            Assert.Empty(_store.Cloud);
            Assert.Equal(0, _connections.ReadCalls);
            return Task.CompletedTask;
        };

        var result = await Service().DeployAsync(Request() with { DeploymentName = "testwf" }, CancellationToken.None);

        Assert.Single(_validation.Calls);
        Assert.Equal("env-2", result.TargetEnvironmentId);
        Assert.Single(_store.Cloud);
    }

    [Fact]
    public async Task ValidationWarningsAndGraphLimitationsReachDeploymentOutput()
    {
        Register();
        _validation.Outcome = new() { Warnings = ["Backend warning.", "Studio designer-graph recompilation was not verified."] };

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.All(_validation.Outcome.Warnings, warning => Assert.Contains(warning, result.Warnings));
        Assert.Contains(result.ToTextLines(), line => line.Contains("Studio designer-graph recompilation was not verified.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationAfterValidationStillPreventsUpload()
    {
        Register();
        using var cancellation = new CancellationTokenSource();
        _validation.OnValidate = (_, _, _) =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service().DeployAsync(Request(), cancellation.Token));

        Assert.Empty(_store.Cloud);
        Assert.Equal(0, _connections.ReadCalls);
    }

    [Fact]
    public async Task ASecondDeployUpdatesRatherThanCreates()
    {
        Register();

        await Service().DeployAsync(Request(), CancellationToken.None);
        var second = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal("update", second.Action);
        Assert.False(second.TargetAgentCreated);
    }

    [Fact]
    public async Task PromotingToAnotherEnvironmentKeepsTheSameIdentifier()
    {
        var workflowId = Register();
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment(deploymentName: "testwf", deploymentId: "dep-2", environmentId: "env-2"));

        await Service().DeployAsync(Request(), CancellationToken.None);
        var promoted = await Service().DeployAsync(Request() with { DeploymentName = "testwf" }, CancellationToken.None);

        Assert.Equal(workflowId.ToString(), promoted.McsWorkflowId);
    }

    [Fact]
    public async Task AWorkflowWithEveryReferenceBoundIsActivated()
    {
        Register();
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = true });
        _connections.ActivatedWorkflows.Add("WF Hook 2");

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Published, result.WorkflowState);
    }

    [Fact]
    public async Task AWorkflowWithAnUnboundReferenceStaysADraftAndWarns()
    {
        Register();
        _store.DraftOnPush = true;
        _connections.Views.Add(new CopilotConnectionView { LogicalName = "shared_office365", ConnectorId = "shared_office365", BoundConnectionId = null, IsDeclared = true });
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = false, ConnectionReferences = ["shared_office365"] });

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Draft, result.WorkflowState);
        Assert.Equal(1, result.UnboundConnectionCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("deployment connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APushThatHadToDraftTheWorkflowStillReportsTheUnboundReferences()
    {
        Register();
        _store.DraftOnPush = true;
        _connections.Views.Add(new CopilotConnectionView { LogicalName = "shared_office365", ConnectorId = "shared_office365", BoundConnectionId = null, IsDeclared = true });
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = false, ConnectionReferences = ["shared_office365"] });

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Draft, result.WorkflowState);
        Assert.Equal(1, result.UnboundConnectionCount);
        Assert.NotEqual(0, _connections.ReadCalls);
    }

    [Fact]
    public async Task ADraftDeployCountsAndNamesTheReferencesThePushLeftUnbound()
    {
        Register(activated: false);
        _store.UnboundConnectionReferencesOnPush.AddRange(["cr_teams", "cr_outlook", "cr_sharepoint"]);

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(3, result.UnboundConnectionCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("3 connection reference(s) have no connection: cr_teams, cr_outlook, cr_sharepoint.", StringComparison.Ordinal));
        Assert.Equal(0, _connections.ReadCalls);
    }

    [Fact]
    public async Task ADraftDeployDoesNotNameTheReferencesItDeclaredTwice()
    {
        Register(activated: false);
        _store.DeclaredConnectionReferences.Add("cr_teams");
        _store.UnboundConnectionReferencesOnPush.AddRange(["cr_teams", "cr_outlook"]);

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(2, result.UnboundConnectionCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("1 connection reference(s) have no connection: cr_outlook.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeployCountsWhatTheActivationPassLeftUnboundRatherThanWhatThePushSaw()
    {
        Register();
        _store.DraftOnPush = true;
        _store.UnboundConnectionReferencesOnPush.AddRange(["cr_teams", "cr_outlook", "cr_sharepoint"]);
        _connections.Views.Add(new CopilotConnectionView { LogicalName = "cr_teams", ConnectorId = "shared_teams", Candidates = [ManagedAgentFixtures.Candidate("conn-1")] });
        _connections.Views.Add(new CopilotConnectionView { LogicalName = "cr_outlook", ConnectorId = "shared_office365", IsDeclared = true });
        _connections.Views.Add(new CopilotConnectionView { LogicalName = "cr_sharepoint", ConnectorId = "shared_sharepointonline", IsDeclared = true });
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = false, ConnectionReferences = ["cr_teams", "cr_outlook", "cr_sharepoint"] });

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal("cr_teams", Assert.Single(_connections.Bound).LogicalName);
        Assert.Equal(2, result.UnboundConnectionCount);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("have no connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APushThatHadToDraftTheWorkflowStillPublishesOnceTheConnectionsBind()
    {
        Register();
        _store.DraftOnPush = true;
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = true });
        _connections.ActivatedWorkflows.Add("WF Hook 2");

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Published, result.WorkflowState);
    }

    [Fact]
    public async Task ADeployReportsTheObservedStateWhenAStopWasRefused()
    {
        Register(activated: false);
        _store.ObservedStateOnPush = WorkflowStateProjection.Activated;

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Published, result.WorkflowState);
        Assert.True(result.Published);
    }

    [Fact]
    public async Task ADeployNeverReportsAnUnknownStateAsADraft()
    {
        Register(activated: false);
        _store.ObservedStateOnPush = WorkflowStateProjection.Unknown;

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Unknown, result.WorkflowState);
        Assert.False(result.Published);
        Assert.Null(result.PublishedOn);
    }

    [Fact]
    public async Task APublishedWorkflowReportsItselfPublished()
    {
        Register();
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = true });
        _connections.ActivatedWorkflows.Add("WF Hook 2");

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.True(result.Published);
        Assert.Equal(ManagedAgentFixtures.Now, result.PublishedOn);
    }

    [Fact]
    public async Task ADraftDeployReportsNoPublication()
    {
        Register(activated: false);

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.False(result.Published);
        Assert.Null(result.PublishedOn);
    }

    [Fact]
    public async Task ADraftDeployDropsWhatTheEnvironmentLastReported()
    {
        var workflowId = Register();
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = true });
        _connections.ActivatedWorkflows.Add("WF Hook 2");

        await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.NotEmpty(States().Read(_workspace.Root, "env-1"));

        var folder = WorkflowWorkspaceFixtures.Single(_workspace.Root);
        File.WriteAllText(folder.MetadataPath, File.ReadAllText(folder.MetadataPath).Replace("stateCode: 1", "stateCode: 0", StringComparison.Ordinal).Replace("statusCode: 2", "statusCode: 1", StringComparison.Ordinal));
        _store.Cloud[workflowId] = _store.Cloud[workflowId] with { State = WorkflowStateProjection.Draft };

        await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Empty(States().Read(_workspace.Root, "env-1"));
    }

    [Fact]
    public async Task ADeployRefusesAFolderThatHoldsAnotherWorkflow()
    {
        Register();

        foreach (var folder in WorkflowWorkspace.FindAll(_workspace.Root))
        {
            Directory.Delete(folder.FolderPath, recursive: true);
        }

        WorkflowFixtures.Write(_workspace.Root, "WF Hook 2");

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service().DeployAsync(Request(), CancellationToken.None));

        Assert.Equal("workflow-folder-mismatch", failure.ErrorKind);
        Assert.DoesNotContain(_store.Calls, call => call.StartsWith("upsert:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADraftWorkflowIsNotActivatedWithoutPublish()
    {
        Register(activated: false);

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Draft, result.WorkflowState);
        Assert.Equal(0, _connections.ReadCalls);
    }

    [Fact]
    public async Task ReferencesDeclaredForTheTargetEnvironmentAreWarnedAbout()
    {
        Register();
        _store.DeclaredConnectionReferences.AddRange(["new_sharedteams_aa643948", "new_sharedmsnweather_2a0bcba7"]);

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        var warning = Assert.Single(result.Warnings, line => line.Contains("Declared 2 connection reference", StringComparison.Ordinal));

        Assert.Contains("new_sharedteams_aa643948", warning, StringComparison.Ordinal);
        Assert.Contains("new_sharedmsnweather_2a0bcba7", warning, StringComparison.Ordinal);
        Assert.Contains("deployment connection update", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ADeployCountsTheWorkflowAndEveryReferenceItDeclaredAsPushedItems(int declaredReferences)
    {
        Register();
        _store.DeclaredConnectionReferences.AddRange(Enumerable.Range(0, declaredReferences).Select(index => $"cr_declared_{index}"));

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(1, result.PushedComponentCount);
        Assert.Equal(1 + declaredReferences, result.PushedItemCount);
    }

    [Fact]
    public async Task ADeployThatDeclaredNothingWarnsAboutNoReferences()
    {
        Register();

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.DoesNotContain(result.Warnings, line => line.Contains("Declared", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublishActivatesADraftWorkflow()
    {
        Register(activated: false);
        _connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = Guid.NewGuid().ToString(), DisplayName = "WF Hook 2", CanEnable = true });
        _connections.ActivatedWorkflows.Add("WF Hook 2");

        var result = await Service().DeployAsync(Request(publish: true), CancellationToken.None);

        Assert.Equal(WorkflowStateProjection.Published, result.WorkflowState);
    }

    [Fact]
    public async Task TheDeployResultNamesTheFlowSeparatelyFromTheRecord()
    {
        var workflowId = WorkflowFixtures.Write(_workspace.Root, "Order intake flow");
        _config.Add(_workspace.Root, WorkflowFixtures.Record(displayName: "intake", workflowId: workflowId.ToString()));
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment());

        var result = await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal("Order intake flow", result.WorkflowName);
        Assert.Equal("intake", result.DisplayName);
        Assert.StartsWith("Deployed workflow 'Order intake flow' (record 'intake') to devwf", result.ToTextLines()[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADevDeployChecksForUnpulledChangesBeforeItUploads()
    {
        var workflowId = Register();

        await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal([$"unpulled:{workflowId}", $"upsert:{workflowId}"], _store.Calls);
    }

    [Theory]
    [InlineData(DeploymentStages.Dev)]
    [InlineData(" Dev ")]
    public async Task ADevDeployIsRefusedBeforeAnythingChangesWhenTheEnvironmentHoldsUnpulledChanges(string stage)
    {
        var workflowId = Register(withDeployment: false);
        _config.Add(_workspace.Root, WorkflowFixtures.Deployment(deploymentType: stage));
        _store.UnpulledChanges.Add(workflowId);
        States().Write(_workspace.Root, "env-1", new Dictionary<string, int> { ["cloud-only"] = WorkflowStateCache.Activated });
        var configuration = File.ReadAllBytes(_workspace.ConfigPath);

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service().DeployAsync(Request(publish: true), CancellationToken.None));

        Assert.Equal("workflow-cloud-changes-would-be-lost", failure.ErrorKind);
        Assert.Equal(ExitCodes.Usage, failure.ExitCode);
        Assert.Equal($"'{WorkflowWorkspace.FolderNameFor("WF Hook 2", workflowId)}' has conflict remote change, and a deploy would replace them.", failure.Message);
        Assert.Equal("Run `msagent agent pull` to get them, or deploy again with --overwrite to replace them.", failure.Remediation);
        Assert.Equal([$"unpulled:{workflowId}"], _store.Calls);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Equal(WorkflowStateCache.Activated, Assert.Single(States().Read(_workspace.Root, "env-1")).Value);
        Assert.Equal(configuration, File.ReadAllBytes(_workspace.ConfigPath));
    }

    [Fact]
    public async Task OverwriteReplacesUnpulledChangesWithoutCheckingForThem()
    {
        var workflowId = Register();

        await Service().DeployAsync(Request(), CancellationToken.None);
        _store.UnpulledChanges.Add(workflowId);
        var replaced = await Service().DeployAsync(Request(overwrite: true), CancellationToken.None);

        Assert.Equal("update", replaced.Action);
        Assert.Equal([$"unpulled:{workflowId}", $"upsert:{workflowId}", $"upsert:{workflowId}"], _store.Calls);
        Assert.Empty(replaced.Warnings);
    }

    [Theory]
    [InlineData(DeploymentStages.Test)]
    [InlineData(DeploymentStages.Prod)]
    public async Task ADeployToATestOrProdSlotReplacesTheCloudCopyWithoutChecking(string deploymentType)
    {
        var workflowId = Register();
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment(deploymentName: "testwf", deploymentId: "dep-2", environmentId: "env-2", deploymentType: deploymentType));
        _store.UnpulledChanges.Add(workflowId);

        var result = await Service().DeployAsync(Request() with { DeploymentName = "testwf" }, CancellationToken.None);

        Assert.Equal("create", result.Action);
        Assert.Equal("env-2", result.TargetEnvironmentId);
        Assert.Equal([$"upsert:{workflowId}"], _store.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaNameIsRejectedBeforeAnythingIsUploadedOrRecorded(bool overwrite)
    {
        Register();
        var configuration = File.ReadAllBytes(_workspace.ConfigPath);

        var failure = await Assert.ThrowsAsync<UsageException>(() => Service().DeployAsync(Request(overwrite: overwrite, schemaName: "con_flow"), CancellationToken.None));

        Assert.Equal("--schema-name does not apply to a workflow, which is addressed by its workflow id. Remove --schema-name.", failure.Message);
        Assert.Empty(_store.Calls);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Equal(configuration, File.ReadAllBytes(_workspace.ConfigPath));
    }

    [Fact]
    public async Task Deploy_WithRetarget_IsRefusedBeforeAnyCloudCall()
    {
        Register();
        var configuration = File.ReadAllBytes(_workspace.ConfigPath);

        var failure = await Assert.ThrowsAsync<UsageException>(() => Service().DeployAsync(Request() with { Retarget = true }, CancellationToken.None));

        Assert.Equal("--retarget applies to an MCS agent, whose workspace connects to one environment. A workflow folder is deployed to each deployment's environment without connecting to it. Remove --retarget.", failure.Message);
        Assert.Empty(_store.Calls);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Equal(configuration, File.ReadAllBytes(_workspace.ConfigPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankSchemaNameIsNotRejected(string schemaName)
    {
        var workflowId = Register();

        var result = await Service().DeployAsync(Request(schemaName: schemaName), CancellationToken.None);

        Assert.Single(_store.Calls, call => call == $"upsert:{workflowId}");
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnUnresolvedDeploymentStopsBeforeCloudOrCacheChanges(bool hasDeployment, bool withSelector)
    {
        Register(withDeployment: hasDeployment);
        States().Write(_workspace.Root, "env-1", new Dictionary<string, int> { ["cloud-only"] = WorkflowStateCache.Activated });
        _workspace.AddFile(Path.Combine(".mcs", "botdefinition.json"), "{\"source\":\"cloud\"}");
        var configuration = File.ReadAllBytes(_workspace.ConfigPath);
        var cachePath = Path.Combine(_workspace.Root, ".mcs", "botdefinition.json");
        var cache = File.ReadAllBytes(cachePath);

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service().DeployAsync(
            new ManagedAgentDeployRequest { Project = _workspace.Root, AgentId = "wf-1", DeploymentName = withSelector ? "no-such-slot" : null },
            CancellationToken.None));

        Assert.Equal(withSelector ? "deployment-not-found" : hasDeployment ? "deployment-selector-required" : "deployment-records-empty", failure.ErrorKind);
        Assert.Contains(hasDeployment ? withSelector ? "no-such-slot" : "Available deployments: devwf" : "no deployment records", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_store.Calls);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Equal(WorkflowStateCache.Activated, Assert.Single(States().Read(_workspace.Root, "env-1")).Value);
        Assert.Equal(configuration, File.ReadAllBytes(_workspace.ConfigPath));
        Assert.Equal(cache, File.ReadAllBytes(cachePath));
    }

    [Fact]
    public async Task DeployRecordsTheDeployerAndTimestamp()
    {
        Register();

        await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Equal(ManagedAgentFixtures.Now, Assert.Single(((IAgentDeploymentRegistry)_config).List(_workspace.Root)).LastDeployedTime);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("https://contoso.crm.dynamics.com/", "22222222-2222-2222-2222-222222222222")]
    public async Task DeployRecordsTheTargetOrganizationAndTheUpsertedWorkflowOnTheSlot(string? recordedUrl, string? recordedWorkflowId)
    {
        var workflowId = Register(withDeployment: false);
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment() with { DataverseUrl = recordedUrl, McsWorkflowId = recordedWorkflowId });

        await Service().DeployAsync(Request(), CancellationToken.None);

        var deployment = Assert.Single(((IAgentDeploymentRegistry)_config).List(_workspace.Root));
        Assert.Equal(CopilotTestFixtures.DataverseOrganization, deployment.DataverseUrl);
        Assert.Equal(workflowId.ToString(), deployment.McsWorkflowId);
        Assert.Null(deployment.McsAgentId);
    }

    [Fact]
    public async Task DeployRefusesConflictingCoordinatesBeforeUpsertOrStateChanges()
    {
        Register(withDeployment: false);
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment() with
        {
            DataverseUrl = "https://renamed.crm.dynamics.com/",
        });
        var before = File.ReadAllBytes(_workspace.ConfigPath);

        await Assert.ThrowsAsync<EndpointTrustException>(() => Service().DeployAsync(Request(), default));

        Assert.Empty(_store.Calls);
        Assert.Equal(0, _connections.ReadCalls);
        Assert.Equal(before, File.ReadAllBytes(_workspace.ConfigPath));
    }

    [Fact]
    public async Task ADeployToAnotherEnvironmentRecordsThatEnvironmentsOrganizationOnItsSlotOnly()
    {
        var workflowId = Register();
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment(deploymentName: "testwf", deploymentId: "dep-2", environmentId: "env-2", deploymentType: DeploymentStages.Test));

        await Service("https://fabrikam.crm.dynamics.com/").DeployAsync(Request() with { DeploymentName = "testwf" }, CancellationToken.None);

        var deployments = ((IAgentDeploymentRegistry)_config).List(_workspace.Root);
        var test = Assert.Single(deployments, deployment => deployment.DeploymentId == "dep-2");
        var develop = Assert.Single(deployments, deployment => deployment.DeploymentId == "dep-1");
        Assert.Equal("https://fabrikam.crm.dynamics.com/", test.DataverseUrl);
        Assert.Equal(workflowId.ToString(), test.McsWorkflowId);
        Assert.Null(develop.DataverseUrl);
        Assert.Null(develop.McsWorkflowId);
    }

    [Fact]
    public async Task DeployWritesNoCloudCache()
    {
        Register();

        await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_workspace.Root, ".mcs", "botdefinition.json")));
    }

    [Fact]
    public async Task DeployIssuesOneUpsertPerRun()
    {
        var workflowId = Register();

        await Service().DeployAsync(Request(), CancellationToken.None);

        Assert.Single(_store.Calls, call => call == $"upsert:{workflowId}");
    }

    [Fact]
    public async Task ADeployStillRefusesAWorkspaceRootThatIsGone()
    {
        WorkflowFixtures.RegisterNested(_config, _workspace.Root, "WFHook2");

        Directory.Delete(Path.Combine(_workspace.Root, "WFHook2"), recursive: true);

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service().DeployAsync(Request(), CancellationToken.None));

        Assert.Equal("workspace-missing", failure.ErrorKind);
        Assert.DoesNotContain(_store.Calls, call => call.StartsWith("upsert:", StringComparison.Ordinal));
    }
}

public sealed class WorkflowPullServiceTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = new(withProjectFile: false);
    private readonly FakeWorkflowStorePort _store = new();
    private readonly FakeCopilotFileSystem _fileSystem = new();
    private readonly JsonAgentConfigStore _config = ManagedAgentFixtures.Store();

    public void Dispose() => _workspace.Dispose();

    private WorkflowStateCache States() => ManagedAgentFixtures.WorkflowStates(_fileSystem);

    private WorkflowPullService Service() => new(
        new WorkflowProjectResolver(ManagedAgentFixtures.AgentResolver(_config), new AgentConfigLocator(), ManagedAgentFixtures.Resolver(), new FakeWorkflowWorkspacePort()),
        _store,
        States());

    private Guid Register(string name = "WF Hook 2")
    {
        var workflowId = WorkflowFixtures.Write(_workspace.Root, name);

        _config.Add(_workspace.Root, WorkflowFixtures.Record(workflowId: workflowId.ToString()));
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment());
        _store.Cloud[workflowId] = new WorkflowDocument { WorkflowId = workflowId, Name = name, State = WorkflowStateProjection.Activated };

        return workflowId;
    }

    private ManagedAgentPullRequest Request() => new() { Project = _workspace.Root, AgentId = "wf-1", DeploymentName = "devwf" };

    private const string NestedFolder = "WFHook2";

    private Guid RegisterNested()
    {
        var workflowId = WorkflowFixtures.RegisterNested(_config, _workspace.Root, NestedFolder);

        _store.Cloud[workflowId] = new WorkflowDocument { WorkflowId = workflowId, Name = "WF Hook 2", State = WorkflowStateProjection.Activated };

        return workflowId;
    }

    [Fact]
    public async Task PullRefusesToReplaceALocalEditTheEnvironmentHasNotSeen()
    {
        var workflowId = Register();
        var folder = WorkflowWorkspaceFixtures.Single(_workspace.Root);

        _store.CloudDefinition[workflowId] = "{\"properties\":{\"from\":\"cloud\"}}";
        _store.LastSynced[workflowId] = File.ReadAllText(folder.DefinitionPath);
        File.WriteAllText(folder.DefinitionPath, "{\"properties\":{\"from\":\"local\"}}");

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service().PullAsync(Request(), CancellationToken.None));

        Assert.Equal("workflow-local-changes-would-be-lost", failure.ErrorKind);
        Assert.Contains("--overwrite", failure.Remediation!, StringComparison.Ordinal);
        Assert.Equal("{\"properties\":{\"from\":\"local\"}}", File.ReadAllText(folder.DefinitionPath));
    }

    [Fact]
    public async Task PullWithOverwriteReplacesALocalEdit()
    {
        var workflowId = Register();
        var folder = WorkflowWorkspaceFixtures.Single(_workspace.Root);

        _store.CloudDefinition[workflowId] = "{\"properties\":{\"from\":\"cloud\"}}";
        _store.LastSynced[workflowId] = File.ReadAllText(folder.DefinitionPath);
        File.WriteAllText(folder.DefinitionPath, "{\"properties\":{\"from\":\"local\"}}");

        var result = await Service().PullAsync(Request() with { Overwrite = true }, CancellationToken.None);

        Assert.Equal("workflow-pulled", result.Status);
        Assert.Equal("{\"properties\":{\"from\":\"cloud\"}}", File.ReadAllText(WorkflowWorkspaceFixtures.Single(_workspace.Root).DefinitionPath));
    }

    [Fact]
    public async Task PullReportsUpToDateWhenNothingChanged()
    {
        Register();

        await Service().PullAsync(Request(), CancellationToken.None);
        var second = await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal("up-to-date", second.Status);
        Assert.Equal(0, second.ChangeCount);
    }

    [Fact]
    public async Task PullReportsTheWarningsTheDownloadGave()
    {
        Register();
        _store.WarningsOnDownload = ["'WF Hook 2' also has a draft in env-1 that was saved in the designer but not published, so only the published version was written. Publish the draft in the designer to get it."];

        var result = await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal(_store.WarningsOnDownload, result.Warnings);
        Assert.Contains($"  warning    {_store.WarningsOnDownload[0]}", result.ToTextLines());
    }

    [Fact]
    public async Task PullRenamesTheFolderWhenTheCloudNameChanged()
    {
        var workflowId = Register();
        var previousFolder = WorkflowWorkspaceFixtures.Single(_workspace.Root).FolderPath;
        _store.Cloud[workflowId] = new WorkflowDocument { WorkflowId = workflowId, Name = "Renamed In Portal", State = WorkflowStateProjection.Activated };

        var result = await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal($"RenamedInPortal-{workflowId}", WorkflowWorkspaceFixtures.Single(_workspace.Root).FolderName);
        Assert.Equal("Renamed In Portal", result.WorkflowName);
        Assert.Equal(previousFolder, result.PreviousFolder);
        Assert.Equal(WorkflowWorkspaceFixtures.Single(_workspace.Root).FolderPath, result.WorkflowFolder);
        Assert.Contains($"  renamed    {previousFolder} -> {result.WorkflowFolder}", result.ToTextLines());
    }

    [Fact]
    public async Task PullRestoresAWorkflowWhoseFilesWereDeleted()
    {
        var workflowId = Register();

        foreach (var folder in WorkflowWorkspace.FindAll(_workspace.Root))
        {
            Directory.Delete(folder.FolderPath, recursive: true);
        }

        var result = await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal("workflow-pulled", result.Status);
        Assert.Equal(workflowId, WorkflowWorkspaceFixtures.Single(_workspace.Root).WorkflowId);
    }

    [Fact]
    public async Task PullRestoresAWorkflowWhoseWorkspaceWasDeleted()
    {
        var workflowId = Register();

        Directory.Delete(WorkflowWorkspace.WorkflowsDirectory(_workspace.Root), recursive: true);

        await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal(workflowId, WorkflowWorkspaceFixtures.Single(_workspace.Root).WorkflowId);
    }

    [Fact]
    public async Task PullRefusesAFolderThatHoldsAnotherWorkflow()
    {
        Register();

        foreach (var folder in WorkflowWorkspace.FindAll(_workspace.Root))
        {
            Directory.Delete(folder.FolderPath, recursive: true);
        }

        WorkflowFixtures.Write(_workspace.Root, "WF Hook 2");

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service().PullAsync(Request(), CancellationToken.None));

        Assert.Equal("workflow-folder-mismatch", failure.ErrorKind);
    }

    [Fact]
    public async Task PullWritesNoCloudCache()
    {
        Register();

        await Service().PullAsync(Request(), CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_workspace.Root, ".mcs", "botdefinition.json")));
    }

    [Fact]
    public async Task PullRestoresAWorkflowWhoseWorkspaceRootWasDeleted()
    {
        var workflowId = RegisterNested();

        Directory.Delete(Path.Combine(_workspace.Root, NestedFolder), recursive: true);

        var result = await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal("workflow-pulled", result.Status);
        Assert.Equal(workflowId, WorkflowWorkspaceFixtures.Single(Path.Combine(_workspace.Root, NestedFolder)).WorkflowId);
    }

    [Fact]
    public async Task PullRecordsTheStateTheEnvironmentReported()
    {
        var workflowId = Register();

        await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateCache.Activated, States().Read(_workspace.Root, "env-1")[workflowId.ToString()]);
    }

    [Fact]
    public async Task PullReplacesAStaleActivationStateWithWhatTheCloudNowReports()
    {
        var workflowId = Register();

        await Service().PullAsync(Request(), CancellationToken.None);

        _store.Cloud[workflowId] = _store.Cloud[workflowId] with { State = WorkflowStateProjection.Draft };

        await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateCache.Draft, States().Read(_workspace.Root, "env-1")[workflowId.ToString()]);
    }

    [Fact]
    public async Task TheStatePullRecordedIsTheStateAReportReads()
    {
        var workflowId = Register();
        _store.Cloud[workflowId] = _store.Cloud[workflowId] with { State = WorkflowStateProjection.Draft };

        await Service().PullAsync(Request(), CancellationToken.None);

        var reported = WorkflowStateProjection.FromCache(
            [new CopilotWorkflowView { WorkflowId = workflowId.ToString(), DisplayName = "WF Hook 2", IsActivatedLocally = null }],
            States().Read(_workspace.Root, "env-1"));

        Assert.Equal(WorkflowStateProjection.Draft, Assert.Single(reported).State);
    }

    [Fact]
    public async Task PullForgetsAStateTheCacheCannotRecord()
    {
        var workflowId = Register();

        await Service().PullAsync(Request(), CancellationToken.None);

        _store.Cloud[workflowId] = _store.Cloud[workflowId] with { State = WorkflowStateProjection.Suspended };

        await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Empty(States().Read(_workspace.Root, "env-1"));
    }

    [Fact]
    public async Task PullLeavesWhatAnotherEnvironmentReportedAlone()
    {
        Register();
        States().Write(_workspace.Root, "env-other", new Dictionary<string, int> { ["wf-other"] = WorkflowStateCache.Draft });

        await Service().PullAsync(Request(), CancellationToken.None);

        Assert.Equal(WorkflowStateCache.Draft, States().Read(_workspace.Root, "env-other")["wf-other"]);
    }
}

public sealed class WorkflowDeleteServiceTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = new(withProjectFile: false);
    private readonly FakeWorkflowStorePort _store = new();
    private readonly JsonAgentConfigStore _config = ManagedAgentFixtures.Store();

    public void Dispose() => _workspace.Dispose();

    private WorkflowDeleteService Service(IConfirmationPrompt? prompt = null, IManagedAgentRegistry? agents = null, Core.Copilot.CopilotEnvironmentResolver? environments = null) => new(
        ManagedAgentFixtures.AgentResolver(_config),
        new WorkflowProjectResolver(ManagedAgentFixtures.AgentResolver(_config), new AgentConfigLocator(), environments ?? Environments(), new FakeWorkflowWorkspacePort()),
        agents ?? _config,
        environments ?? Environments(),
        _store,
        prompt ?? new ScriptedConfirmationPrompt { Answer = true });

    private static Core.Copilot.CopilotEnvironmentResolver Environments() =>
        ManagedAgentFixtures.Resolver(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization), EnvironmentFixtures.Environment("env-2", instanceUrl: CopilotTestFixtures.DataverseOrganization));

    private Guid Register(bool inCloud = true)
    {
        var workflowId = WorkflowFixtures.Write(_workspace.Root, "WF Hook 2");

        _config.Add(_workspace.Root, WorkflowFixtures.Record(workflowId: workflowId.ToString()));
        ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment());

        if (inCloud)
        {
            _store.Cloud[workflowId] = new WorkflowDocument { WorkflowId = workflowId, Name = "WF Hook 2", State = WorkflowStateProjection.Activated };
        }

        return workflowId;
    }

    private ManagedAgentDeleteRequest Request() => new() { Project = _workspace.Root, AgentId = "wf-1", NonInteractive = false };

    [Theory]
    [InlineData(false, AuthPrincipalType.ServicePrincipal, false)]
    [InlineData(true, AuthPrincipalType.ServicePrincipal, false)]
    [InlineData(false, AuthPrincipalType.User, true)]
    [InlineData(true, AuthPrincipalType.User, true)]
    [InlineData(false, AuthPrincipalType.User, false)]
    [InlineData(true, AuthPrincipalType.User, false)]
    public async Task Delete_RequiresUserAndVerifiedTargetBeforeRemoteLookup(
        bool explicitDeployment, AuthPrincipalType principal, bool rejectIdentity)
    {
        Register();
        var deployment = Assert.Single(((IAgentDeploymentRegistry)_config).List(_workspace.Root));
        _config.Update(_workspace.Root, deployment with { DataverseUrl = CopilotTestFixtures.DataverseOrganization });
        var inventory = new FakeEnvironmentClient();
        var identity = new RecordingEnvironmentIdentity
        {
            Failure = rejectIdentity ? new EndpointTrustException("The organization belongs to another environment.") : null,
        };
        var (environments, _, tokens) = await ProfilePrincipalPreflightTests.ContextAsync(
            principal, inventory: inventory, identity: identity, dataverseCoordinates: !explicitDeployment);
        var prompt = new ScriptedConfirmationPrompt();
        var service = Service(prompt, environments: environments);
        var request = Request() with { DeploymentName = explicitDeployment ? "devwf" : null };

        if (principal == AuthPrincipalType.ServicePrincipal || rejectIdentity)
        {
            var failure = await Assert.ThrowsAnyAsync<AgentHostingException>(() => service.DeleteAsync(request, default));
            Assert.IsType(principal == AuthPrincipalType.ServicePrincipal ? typeof(UserPrincipalRequiredException) : typeof(EndpointTrustException), failure);
            Assert.Equal(principal == AuthPrincipalType.ServicePrincipal ? 0 : 1, identity.Targets.Count);
            Assert.Empty(_store.AgentUseReads);
            Assert.Empty(_store.Calls);
            Assert.Equal(0, prompt.Calls);
            Assert.Single(_store.Cloud);
            Assert.Single(_config.List(_workspace.Root));
            Assert.Single(((IAgentDeploymentRegistry)_config).List(_workspace.Root));
        }
        else
        {
            await service.DeleteAsync(request, default);
            var verified = Assert.Single(_store.DeletedEnvironments);
            Assert.True(verified.DataverseIdentityVerified);
            Assert.Equal(Assert.Single(identity.Targets).Context, verified.Context);
            Assert.Same(verified, Assert.Single(_store.AgentUseEnvironments));
        }

        Assert.Equal(0, inventory.ListCalls);
        Assert.Empty(tokens.Resources);
    }

    [Fact]
    public async Task DeleteRemovesTheCloudWorkflowAndEveryRecord()
    {
        var workflowId = Register();

        var result = await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.Equal("agent-deleted", result.Status);
        Assert.Equal(workflowId.ToString(), result.McsWorkflowId);
        Assert.Equal(1, result.RemovedAgentDeployments);
        Assert.Empty(_config.List(_workspace.Root));
        Assert.Empty(((IAgentDeploymentRegistry)_config).List(_workspace.Root));
    }

    [Fact]
    public async Task DeleteLeavesLocalFilesAlone()
    {
        Register();
        var folder = WorkflowWorkspaceFixtures.Single(_workspace.Root);

        await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.True(File.Exists(folder.DefinitionPath));
        Assert.True(File.Exists(folder.MetadataPath));
    }

    [Fact]
    public async Task DeleteDeactivatesBeforeDeleting()
    {
        var workflowId = Register();

        await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.True(_store.Calls.IndexOf($"deactivate:{workflowId}") < _store.Calls.IndexOf($"delete:{workflowId}"));
    }

    [Fact]
    public async Task AnAbsentCloudWorkflowStillClearsTheRecords()
    {
        Register(inCloud: false);

        var result = await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.True(result.McsAgentAlreadyAbsent);
        Assert.Equal("agent-deleted", result.Status);
        Assert.Empty(_config.List(_workspace.Root));
    }

    [Fact]
    public async Task OtherDeploymentsAreReportedAsOrphaned()
    {
        Register();
        AddProductionDeployment();

        var result = await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.Equal("env-2", Assert.Single(result.OrphanedTargets).EnvironmentId);
        Assert.Equal(["env-1"], _store.DeletedIn);
        Assert.Empty(_config.List(_workspace.Root));
    }

    [Fact]
    public async Task ARenamedCloudWorkflowIsStillDeletable()
    {
        var workflowId = Register();
        _store.Cloud[workflowId] = new WorkflowDocument { WorkflowId = workflowId, Name = "Renamed In Portal", State = WorkflowStateProjection.Activated };

        var result = await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.Equal("agent-deleted", result.Status);
    }

    [Fact]
    public async Task ADeclinedConfirmationChangesNothing()
    {
        Register();

        var result = await Service(new ScriptedConfirmationPrompt { Answer = false }).DeleteAsync(Request(), CancellationToken.None);

        Assert.Equal("cancelled", result.Status);
        Assert.Single(_config.List(_workspace.Root));
        Assert.Single(_store.Cloud);
    }

    [Fact]
    public async Task ARecordWithNoEnvironmentIsNamedAndNothingIsDeleted()
    {
        _config.Add(_workspace.Root, WorkflowFixtures.Record(environmentId: string.Empty));

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service(new ScriptedConfirmationPrompt { Throws = true }).DeleteAsync(Request(), CancellationToken.None));

        Assert.Equal("agent-environment-missing", failure.ErrorKind);
        Assert.Contains("'WF Hook 2' (wf-1)", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_store.Calls);
        Assert.Single(_config.List(_workspace.Root));
    }

    [Fact]
    public async Task TheHomeEnvironmentIsReportedAsOrphanedWhenNoDeploymentNamesItAnyMore()
    {
        Register();
        RemoveHomeDeployment();

        var result = await Service().DeleteAsync(Request() with { DeploymentName = "prodwf" }, CancellationToken.None);

        var orphan = Assert.Single(result.OrphanedTargets);

        Assert.Equal("env-1", orphan.EnvironmentId);
        Assert.Equal(WorkflowDeleteService.HomeTargetName, orphan.DeploymentName);
    }

    [Fact]
    public async Task TheConfirmationNamesAnOrphanedHomeEnvironment()
    {
        Register();
        RemoveHomeDeployment();

        var prompt = new ScriptedConfirmationPrompt { Answer = true };

        await Service(prompt).DeleteAsync(Request() with { DeploymentName = "prodwf" }, CancellationToken.None);

        Assert.Contains("home environment", prompt.LastDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheHomeEnvironmentIsNotReportedWhenItIsTheOneBeingDeleted()
    {
        Register();

        var result = await Service().DeleteAsync(Request(), CancellationToken.None);

        Assert.Empty(result.OrphanedTargets);
    }

    [Fact]
    public async Task AnEnvironmentTheHomeAndADeploymentShareIsReportedOnce()
    {
        Register();
        AddProductionDeployment();

        var result = await Service().DeleteAsync(Request() with { DeploymentName = "prodwf" }, CancellationToken.None);

        var orphan = Assert.Single(result.OrphanedTargets);

        Assert.Equal("env-1", orphan.EnvironmentId);
        Assert.Equal("devwf", orphan.DeploymentName);
    }

    [Fact]
    public async Task DeletingAWorkflowAnAgentUsesNamesTheAgentInTheConfirmationAndTheResult()
    {
        var workflowId = Register();
        _store.AgentUseWarnings[workflowId] = WorkflowFixtures.AgentUseWarning;
        var prompt = new ScriptedConfirmationPrompt { Answer = true };

        var result = await Service(prompt).DeleteAsync(Request(), CancellationToken.None);

        Assert.Contains($"  warning      {WorkflowFixtures.AgentUseWarning}", prompt.LastDetail!.Split(System.Environment.NewLine));
        Assert.Equal([("env-1", workflowId)], _store.AgentUseReads);
        Assert.Equal([WorkflowFixtures.AgentUseWarning], result.Warnings);
        Assert.Contains($"  warning      {WorkflowFixtures.AgentUseWarning}", result.ToTextLines());
        Assert.Contains($"delete:{workflowId}", _store.Calls);
    }

    [Fact]
    public async Task DeletingAWorkflowNoAgentUsesShowsNoWarning()
    {
        Register();
        var prompt = new ScriptedConfirmationPrompt { Answer = true };

        var result = await Service(prompt).DeleteAsync(Request(), CancellationToken.None);

        Assert.DoesNotContain("warning", prompt.LastDetail, StringComparison.Ordinal);
        Assert.Empty(result.Warnings);
        Assert.DoesNotContain(result.ToTextLines(), line => line.Contains("warning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANonInteractiveDeleteOfAWorkflowAnAgentUsesDeletesItAndReportsTheWarning()
    {
        var workflowId = Register();
        _store.AgentUseWarnings[workflowId] = WorkflowFixtures.AgentUseWarning;
        var prompt = new ScriptedConfirmationPrompt { Throws = true };

        var result = await Service(prompt).DeleteAsync(Request() with { NonInteractive = true }, CancellationToken.None);

        Assert.Equal(0, prompt.Calls);
        Assert.Equal([WorkflowFixtures.AgentUseWarning], result.Warnings);
        Assert.Contains($"delete:{workflowId}", _store.Calls);
    }

    [Fact]
    public async Task WhenTheAgentsUsingTheWorkflowCannotBeReadNothingIsAskedOrDeleted()
    {
        var workflowId = Register();
        _store.AgentUseThrows = new InvalidOperationException("the service is unavailable");
        var prompt = new ScriptedConfirmationPrompt { Answer = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(prompt).DeleteAsync(Request(), CancellationToken.None));

        Assert.Equal(0, prompt.Calls);
        Assert.DoesNotContain($"delete:{workflowId}", _store.Calls);
        Assert.Single(_store.Cloud);
        Assert.Single(_config.List(_workspace.Root));
    }

    [Fact]
    public async Task WhenTheRecordsCannotBeRemovedAfterTheFlowIsDeletedTheErrorNamesItsEnvironment()
    {
        Register();

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Service(agents: new RefusingAgentRegistry(_config)).DeleteAsync(Request(), CancellationToken.None));

        Assert.Equal("records-survived-cloud-delete", failure.ErrorKind);
        Assert.StartsWith("The cloud agent in env-1 was deleted, but the records for 'wf-1' could not be removed: ", failure.Message, StringComparison.Ordinal);
        Assert.Equal(["env-1"], _store.DeletedIn);
        Assert.Single(_config.List(_workspace.Root));
    }

    [Fact]
    public async Task WhenTheRecordsCannotBeRemovedAndTheFlowWasAlreadyAbsentTheRecordFailureIsReported()
    {
        Register(inCloud: false);

        await Assert.ThrowsAsync<IOException>(() => Service(agents: new RefusingAgentRegistry(_config)).DeleteAsync(Request(), CancellationToken.None));

        Assert.Empty(_store.DeletedIn);
        Assert.Single(_config.List(_workspace.Root));
    }

    [Fact]
    public async Task Delete_WithAllResources_IsAUsageError()
    {
        Register();

        var failure = await Assert.ThrowsAsync<UsageException>(() => Service(new ScriptedConfirmationPrompt { Throws = true }).DeleteAsync(Request() with { AllResources = true }, CancellationToken.None));

        Assert.Contains("--all-resources", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_store.Calls);
        Assert.Single(_config.List(_workspace.Root));
    }

    private void AddProductionDeployment() => ((IAgentDeploymentRegistry)_config).Add(_workspace.Root, WorkflowFixtures.Deployment(deploymentName: "prodwf", deploymentId: "dep-2", environmentId: "env-2"));

    private void RemoveHomeDeployment()
    {
        AddProductionDeployment();

        var deployments = (IAgentDeploymentRegistry)_config;
        var home = deployments.List(_workspace.Root).Single(deployment => deployment.DeploymentId == "dep-1");

        deployments.Remove(_workspace.Root, home.DeploymentId, home.EntityTag);
    }
}

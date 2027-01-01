using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.Agents.Hosting.Cli.Tests.Copilot;

namespace Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

[Collection("CurrentDirectory")]
public sealed class ManagedAgentDeployServiceTests
{
    private static ManagedAgentDeployService Create(JsonAgentConfigStore store, FakeCopilotWorkspacePort workspaces, RecordingAttachPort attach, FakeCopilotCatalogPort? catalog = null, WorkflowActivationPass? activation = null, IManagedAgentRegistry? agents = null, IProgressStatus? progress = null, CopilotEnvironmentResolver? environments = null)
    {
        var resolvedCatalog = catalog ?? new FakeCopilotCatalogPort();
        var resolvedEnvironments = environments ?? ManagedAgentFixtures.Resolver();
        var fileSystem = new SystemCopilotFileSystem();
        var locator = CopilotTestFixtures.Locator(workspaces, fileSystem);

        return new ManagedAgentDeployService(
            ManagedAgentFixtures.AgentResolver(store),
            agents ?? store,
            store,
            resolvedEnvironments,
            locator,
            new CopilotWorkspaceService(workspaces, locator),
            ManagedAgentFixtures.Identities(),
            attach,
            resolvedCatalog,
            new CopilotCatalogService(resolvedCatalog, resolvedEnvironments, locator, new FixedClock(ManagedAgentFixtures.Now), (_, _) => Task.CompletedTask),
            ManagedAgentFixtures.Principals(),
            activation ?? ManagedAgentFixtures.ActivationPass(),
            ManagedAgentFixtures.AgentNames(),
            new FixedClock(ManagedAgentFixtures.Now),
            progress);
    }

    [Fact]
    public async Task Deploy_ActivatesTheWorkflowsWhoseConnectionsAreBound()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "SubmitExpense", CanEnable = true });
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });
        connections.ActivatedWorkflows.Add("SubmitExpense");
        var states = ManagedAgentFixtures.WorkflowStates();

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, states)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        var observed = states.Read(workspace.Root, "env-1");

        Assert.Equal("SubmitExpense", Assert.Single(connections.StateChanges).WorkflowId is not null ? "SubmitExpense" : string.Empty);
        Assert.Equal(WorkflowStateCache.Activated, observed["11111111-1111-1111-1111-111111111111"]);
        Assert.DoesNotContain("22222222-2222-2222-2222-222222222222", observed.Keys);
        Assert.Contains(result.Warnings, warning => warning == "1 workflow is not running. Run `msagent deployment connection update` to see and fix them.");
    }

    [Fact]
    public async Task Deploy_AWorkflowTheServiceWasNeverAskedAbout_IsNotRecordedAsADraft()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "Blocked", CanEnable = false, ConnectionReferences = ["cr_teams"] });
        var states = ManagedAgentFixtures.WorkflowStates();

        await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, states)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Empty(connections.StateChanges);
        Assert.Empty(states.Read(workspace.Root, "env-1"));
    }

    [Fact]
    public async Task Deploy_AWarningAboutAnotherComponentSharingAWorkflowName_IsNotSuppressed()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("Workflow 'SubmitExpense' is not running: the service left it disabled.");
        workspaces.PushWarnings.Add("AI prompt 'SubmitExpense' was not saved: the service refused it.");
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "SubmitExpense", CanEnable = true });
        connections.ActivatedWorkflows.Add("SubmitExpense");

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() =>
            Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
                new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
                CancellationToken.None));

        Assert.Contains("AI prompt 'SubmitExpense'", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Workflow 'SubmitExpense' is not running", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_WhenTheConnectionsCouldNotBeListed_StillReportsTheReferenceAsUnbound()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_teams", "shared_teams") with { CatalogUnavailable = true });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.Contains("not bound", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("could not be checked", StringComparison.Ordinal));
        Assert.Equal(0, connections.BindCalls);
    }

    [Fact]
    public async Task Deploy_WhenAReferenceIsVerifiedBound_SaysNothingAboutIt()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_teams", "shared_teams", "conn-teams"));

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("connection reference", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_DoesNotClaimConnectionsAreBoundWhenTheServiceDeclinesToActivate()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "SubmitExpense", CanEnable = true });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("connections are bound", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning == "1 workflow is not running. Run `msagent deployment connection update` to see and fix them.");
    }

    [Fact]
    public async Task Deploy_BindsAReferenceThatExactlyOneConnectedConnectionSatisfies()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(new CopilotConnectionView
        {
            LogicalName = "cr_teams",
            ConnectorId = "shared_teams",
            Candidates = [new CopilotConnectionCandidate { ConnectionId = "conn-1", DisplayName = "op@contoso.com", Status = "Connected", Owner = ManagedAgentFixtures.Principal }],
        });

        await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        var binding = Assert.Single(connections.Bound);
        Assert.Equal("cr_teams", binding.LogicalName);
        Assert.Equal("conn-1", binding.ConnectionId);
    }

    [Fact]
    public async Task Deploy_BindsOnlyTheConnectionTheOperatorOwns()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(new CopilotConnectionView
        {
            LogicalName = "cr_teams",
            ConnectorId = "shared_teams",
            Candidates =
            [
                new CopilotConnectionCandidate { ConnectionId = "conn-1", DisplayName = "op@contoso.com", Status = "Connected", Owner = ManagedAgentFixtures.Principal },
                new CopilotConnectionCandidate { ConnectionId = "conn-2", DisplayName = "svc@contoso.com", Status = "Connected", Owner = "svc@contoso.com" },
                new CopilotConnectionCandidate { ConnectionId = "conn-3", DisplayName = "svc@contoso.com", Status = "Connected", Owner = "svc@contoso.com" },
            ],
        });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("conn-1", Assert.Single(connections.Bound).ConnectionId);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("cr_teams", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_BindsNothingWhenEveryConnectionBelongsToSomebodyElse()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(new CopilotConnectionView
        {
            LogicalName = "cr_teams",
            ConnectorId = "shared_teams",
            Candidates =
            [
                new CopilotConnectionCandidate { ConnectionId = "conn-2", DisplayName = "svc@contoso.com", Status = "Connected", Owner = "svc@contoso.com" },
                new CopilotConnectionCandidate { ConnectionId = "conn-3", DisplayName = "alice@contoso.com", Status = "Connected", Owner = "alice@contoso.com" },
            ],
        });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(0, connections.BindCalls);
        Assert.Contains(result.Warnings, warning => warning.Contains("not connected", StringComparison.Ordinal) || warning.Contains("connection reference", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_DoesNotRebindAReferenceThatIsAlreadyBound()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(new CopilotConnectionView
        {
            LogicalName = "cr_teams",
            ConnectorId = "shared_teams",
            BoundConnectionId = "conn-1",
            BoundConnectionExists = true,
            Candidates = [new CopilotConnectionCandidate { ConnectionId = "conn-1", DisplayName = "op@contoso.com", Status = "Connected" }],
        });

        await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(0, connections.BindCalls);
    }

    [Fact]
    public async Task Deploy_DropsThePushWarningForAWorkflowTheActivationPassStarted()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("Workflow 'SubmitExpense' is not running: the service left it disabled.");
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "SubmitExpense", CanEnable = true });
        connections.ActivatedWorkflows.Add("SubmitExpense");

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("left it disabled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_DropsThePushWarningForAWorkflowThePassAlsoReported()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("Workflow 'NotifyOnReject' is not running: the service left it disabled.");
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("left it disabled", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning == "1 workflow is not running. Run `msagent deployment connection update` to see and fix them.");
    }

    [Fact]
    public async Task Deploy_DropsTheAttachWarningForAWorkflowThePassAlsoReported()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = Connecting(workspaces);
        attach.AttachWarnings.Add("Workflow 'NotifyOnReject' is not running: the service left it disabled.");
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });

        var result = await Create(store, workspaces, attach, activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("left it disabled", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning == "1 workflow is not running. Run `msagent deployment connection update` to see and fix them.");
    }

    [Fact]
    public async Task Deploy_KeepsAWorkflowWarningThatCarriesAServiceError()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add(DeployWarningText.WorkflowNotActivated("NotifyOnReject", "Dataverse request failed (400)."));
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.Contains("Dataverse request failed (400)", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning == "1 workflow is not running. Run `msagent deployment connection update` to see and fix them.");
    }

    [Fact]
    public async Task Deploy_KeepsAPushWarningTheCountsDoNotRestate()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("A component was refused: ExportKeyInvalidCreate on cre98_AgentC1.cr.WX3p-EQ4");
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.Contains("ExportKeyInvalidCreate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_WithPublish_WithholdsItWhenAPushWarningSurvived()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("A component was refused: ExportKeyInvalidCreate on cre98_AgentC1.cr.WX3p-EQ4");
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() =>
            Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
                new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
                CancellationToken.None));

        Assert.Contains("ExportKeyInvalidCreate", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_WhenTheActivationPassCannotRead_KeepsTheDetailedWarnings()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add(DeployWarningText.WorkflowNotActivated("NotifyOnReject", "Dataverse request failed (400)."));
        workspaces.PushWarnings.Add("A component was refused: ExportKeyInvalidCreate");
        var connections = new FakeConnectionPort { ReadThrows = new InvalidOperationException("the catalog is unreachable") };

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.Contains("Dataverse request failed (400)", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("ExportKeyInvalidCreate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_WhenTheActivationPassCannotRead_KeepsThePushWarnings()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("Workflow 'NotifyOnReject' is not running: the service left it disabled.");
        var connections = new FakeConnectionPort { ReadThrows = new InvalidOperationException("the catalog is unreachable") };

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.Contains("left it disabled", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, warning => warning.Contains("could not be activated after the push", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_WhenOneReferenceIsUnbound_ReadsAsASentence()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_teams", "shared_teams") with { CatalogUnavailable = true });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.StartsWith("1 connection reference is not bound.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_CountsUnboundReferencesAndNotRunningWorkflowsInOneWarning()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_teams", "shared_teams"));
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_spo", "shared_sharepointonline"));
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "SubmitExpense", CanEnable = false, ConnectionReferences = ["cr_teams"] });
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_spo"] });

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, ManagedAgentFixtures.WorkflowStates())).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(
            "2 workflows are not running and 2 connection references are not bound. Run `msagent deployment connection update` to see and fix them.",
            Assert.Single(result.Warnings));
        Assert.Equal(2, result.UnboundConnectionCount);
    }

    [Fact]
    public async Task Deploy_NeverAttemptsToActivateAWorkflowThatCannotBeEnabled()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort();
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "NotifyOnReject", CanEnable = false, ConnectionReferences = ["cr_teams"] });

        await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Empty(connections.StateChanges);
    }

    [Fact]
    public async Task Deploy_WhenActivationFails_ReportsItWithoutFailingTheDeploy()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var connections = new FakeConnectionPort { ReadThrows = new InvalidOperationException("the service is unavailable") };

        var result = await Create(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Contains(result.Warnings, warning => warning.Contains("could not be activated after the push", StringComparison.Ordinal));
    }

    private static RecordingAttachPort Connecting(FakeCopilotWorkspacePort workspaces) => new() { Connects = workspaces };

    private static FakeCopilotWorkspacePort Fresh(out FakeCopilotWorkspacePort workspaces, bool connected = false)
    {
        workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = connected };
        return workspaces;
    }

    private static (TemporaryWorkspace Workspace, JsonAgentConfigStore Store) Registered(string stage = DeploymentStages.Dev, string environmentId = "env-1", bool withProjectFile = true, bool withDeployment = true, bool classic = false, string homeEnvironmentId = "env-1")
    {
        var workspace = classic ? TemporaryWorkspace.Classic() : new TemporaryWorkspace(withProjectFile);
        var store = ManagedAgentFixtures.Store();

        store.Add(workspace.Root, ManagedAgentFixtures.Agent(environmentId: homeEnvironmentId));
        if (withDeployment)
        {
            store.Add(workspace.Root, ManagedAgentFixtures.Deployment(name: stage, stage: stage, environmentId: environmentId) with { HomeEnvironmentId = homeEnvironmentId });
        }

        return (workspace, store);
    }

    [Fact]
    public async Task Deploy_WithNoCloudBaseline_Reattaches()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
                var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("reattach", result.Action);
        Assert.True(result.TargetAgentCreated);
        Assert.False(attach.LastCommand!.AllowRetarget);
    }

    [Fact]
    public async Task Deploy_WhenItCreatesTheCloudAgent_Overwrites()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.True(result.TargetAgentCreated);
        Assert.True(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_OfACopyHoldingALeftoverCopyManifest_CreatesItsOwnAgentInTheDeploymentsEnvironmentLikeAnyFirstDeploy()
    {
        var (workspace, store) = Registered(environmentId: "env-test", homeEnvironmentId: "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        workspace.AddFile("copy.sync.yaml", $"status: pending\ndestination:\n  schemaName: con_agent\n  agentId: {ManagedAgentFixtures.CopyAgentId}\n  environmentId: env-1\n");
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);
        var environments = ManagedAgentFixtures.Resolver(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization), EnvironmentFixtures.Environment("env-test", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var result = await Create(store, workspaces, attach, environments: environments).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.True(result.TargetAgentCreated);
        Assert.Equal(1, attach.Calls);
        Assert.Equal("env-test", attach.LastCommand!.Environment.EnvironmentId);
        Assert.Null(attach.LastCommand.ExpectedAgentId);
        Assert.Equal(attach.AgentId, result.TargetMcsAgentId);
        Assert.Equal(attach.AgentId, store.List(workspace.Root).Single().McsAgentId);
        Assert.False(Directory.Exists(CopyProjectState.Root(workspace.Root)));
    }

    [Fact]
    public async Task Deploy_WhenItAdoptsAnExistingCloudAgent_KeepsConflictDetection()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = new RecordingAttachPort { AgentCreated = false, OnAttach = () => workspaces.WorkspaceExists = true };

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("reattach", result.Action);
        Assert.False(result.TargetAgentCreated);
        Assert.False(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_WhenItAdoptsAnExistingCloudAgent_StillHonoursAnExplicitOverwrite()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = new RecordingAttachPort { AgentCreated = false, OnAttach = () => workspaces.WorkspaceExists = true };

        await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None);

        Assert.True(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_WithABaselineInTheTargetEnvironment_Pushes()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var attach = new RecordingAttachPort();
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("push", result.Action);
        Assert.Equal(0, attach.Calls);
        Assert.Equal("agent-1", result.TargetMcsAgentId);
    }

    [Fact]
    public async Task Deploy_WithABaselineInAnotherEnvironment_Retargets()
    {
        var (workspace, store) = Registered(DeploymentStages.Prod, "env-prod");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = Connecting(workspaces);
        var environments = ManagedAgentFixtures.Resolver(
            EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization),
            EnvironmentFixtures.Environment("env-prod", instanceUrl: CopilotTestFixtures.DataverseOrganization));

        var service = new ManagedAgentDeployService(
            ManagedAgentFixtures.AgentResolver(store),
            store,
            store,
            environments,
            CopilotTestFixtures.Locator(workspaces, new SystemCopilotFileSystem()),
            new CopilotWorkspaceService(workspaces, CopilotTestFixtures.Locator(workspaces, new SystemCopilotFileSystem())),
            ManagedAgentFixtures.Identities(),
            attach,
            new FakeCopilotCatalogPort(),
            new CopilotCatalogService(new FakeCopilotCatalogPort(), environments, CopilotTestFixtures.Locator(new FakeCopilotWorkspacePort(), new SystemCopilotFileSystem()), new FixedClock(ManagedAgentFixtures.Now), (_, _) => Task.CompletedTask),
            ManagedAgentFixtures.Principals(),
            ManagedAgentFixtures.ActivationPass(),
            ManagedAgentFixtures.AgentNames(),
            new FixedClock(ManagedAgentFixtures.Now));

        var result = await service.DeployAsync(new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "prod", Retarget = true }, CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.True(attach.LastCommand!.AllowRetarget);
    }

    [Fact]
    public async Task Deploy_RecordsTheDeployTimeOnTheSlot()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);

        await Create(store, Fresh(out var workspaces), Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(ManagedAgentFixtures.Now, store.Read(workspace.Root).AgentDeployments[0].LastDeployedTime);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(CopilotTestFixtures.DataverseOrganization, "11111111-1111-1111-1111-111111111111")]
    public async Task Deploy_RecordsTheTargetOrganizationAndTheAttachedAgentOnTheSlot(string? recordedUrl, string? recordedAgentId)
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.Read(workspace.Root).AgentDeployments.Single() with { DataverseUrl = recordedUrl, McsAgentId = recordedAgentId });
        var attach = Connecting(Fresh(out var workspaces));

        await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        var deployment = store.Read(workspace.Root).AgentDeployments.Single();
        Assert.Equal(CopilotTestFixtures.DataverseOrganization, deployment.DataverseUrl);
        Assert.Equal(attach.AgentId, deployment.McsAgentId);
        Assert.Null(deployment.McsWorkflowId);
    }

    [Fact]
    public async Task Deploy_RefusesConflictingStoredOrganizationBeforeAnyMutation()
    {
        var (workspace, store) = Registered();
        using var disposable = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.Read(workspace.Root).AgentDeployments.Single() with
        {
            DataverseUrl = "https://renamed.crm.dynamics.com/",
        });
        var before = File.ReadAllText(new AgentConfigLocator().ConfigFilePath(workspace.Root));
        var attach = Connecting(Fresh(out var workspaces));

        await Assert.ThrowsAsync<EndpointTrustException>(() => Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" }, default));

        Assert.Equal(0, attach.Calls);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Equal(before, File.ReadAllText(new AgentConfigLocator().ConfigFilePath(workspace.Root)));
    }

    [Fact]
    public async Task Deploy_ThatPushesToTheConnectedAgent_RecordsItOnTheSlot()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { AgentIdReturns = "33333333-3333-3333-3333-333333333333" };

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        var deployment = store.Read(workspace.Root).AgentDeployments.Single();
        Assert.Equal("push", result.Action);
        Assert.Equal("33333333-3333-3333-3333-333333333333", deployment.McsAgentId);
        Assert.Equal(CopilotTestFixtures.DataverseOrganization, deployment.DataverseUrl);
    }

    [Fact]
    public async Task Deploy_WhenTheBoundAgentWasDeleted_RebindsInsteadOfPushingAtNothing()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = Connecting(workspaces);
        var catalog = new FakeCopilotCatalogPort { GetAgentThrows = CopilotStudioException.AgentNotFound("agent-1") };

        var result = await Create(store, workspaces, attach, catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("reattach", result.Action);
        Assert.Equal(1, attach.Calls);
        Assert.True(attach.LastCommand!.AllowRetarget);
        Assert.Contains(result.Warnings, warning => warning.Contains("no longer exists", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deploy_WhenTheBoundAgentStillExists_PushesWithoutReattaching()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = Connecting(workspaces);

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("push", result.Action);
        Assert.Equal(0, attach.Calls);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Deploy_WhenThePushFails_NamesTheStageAndWhatExistsRemotely()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false, PushThrows = new InvalidOperationException("Improper response, not implemented") };
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal("deploy-incomplete", failure.ErrorKind);
        Assert.Contains("push", failure.Message, StringComparison.Ordinal);
        Assert.Contains("con_agent", failure.Message, StringComparison.Ordinal);
        Assert.Contains("was created", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Improper response, not implemented", failure.Message, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Re-running is safe", failure.Remediation!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_WhenThePushFails_RecordsNothingOnTheSlot()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false, PushThrows = new InvalidOperationException("boom") };
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        var deployment = store.Read(workspace.Root).AgentDeployments[0];
        Assert.Null(deployment.LastDeployedTime);
        Assert.Null(deployment.DataverseUrl);
        Assert.Null(deployment.McsAgentId);
    }

    [Fact]
    public async Task Deploy_AConflictStaysAConflictRatherThanBecomingADeployFailure()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.PushConflictsRequirePull, failure.ErrorKind);
    }

    [Fact]
    public async Task Deploy_ACloudChangeThatStopsThePushStaysActionableRatherThanBecomingADeployFailure()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.PushThrowsSequence.Enqueue(CopilotStudioException.RemoteChangedDuringPush(true, new InvalidOperationException("The agent was changed in the cloud while you were editing it.")));

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.RemoteChangedDuringPush, failure.ErrorKind);
        Assert.Contains("msagent agent pull", failure.Remediation!, StringComparison.Ordinal);
        Assert.Contains("knowledge files you changed locally", failure.Remediation!, StringComparison.Ordinal);
        Assert.Null(store.Read(workspace.Root).AgentDeployments[0].LastDeployedTime);
    }

    [Fact]
    public async Task Deploy_AnUnreadableWorkspaceStaysActionableRatherThanBecomingADeployFailure()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.PushThrowsSequence.Enqueue(CopilotStudioException.WorkspaceFilesUnreadable(
            "1 workspace file could not be read:\n  tools/lookup_order.tool.yml(12,1): The file still contains merge conflict markers.",
            new InvalidOperationException("unreadable")));

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.WorkspaceFilesUnreadable, failure.ErrorKind);
        Assert.Contains("tools/lookup_order.tool.yml(12,1)", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deploy_AWorkflowToolWithAnEmptyIdStaysActionableRatherThanBecomingADeployFailure()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.PushThrowsSequence.Enqueue(CopilotStudioException.WorkflowToolIdEmpty(
            ["Empty Workflow Id Tool (cli_Agent.tool.EmptyWorkflowIdTool)"]));
        var catalog = new FakeCopilotCatalogPort();

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces), catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
            CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.WorkflowToolIdEmpty, failure.ErrorKind);
        Assert.Contains("cli_Agent.tool.EmptyWorkflowIdTool", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, catalog.PublishCalls);
        Assert.Null(store.Read(workspace.Root).AgentDeployments[0].LastDeployedTime);
    }

    [Fact]
    public async Task Deploy_AMissingConnectionReferenceStaysActionableRatherThanBecomingADeployFailure()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.PushThrowsSequence.Enqueue(CopilotStudioException.MissingConnectionReference("env-1", [], CopilotTestFixtures.MissingEntity()));
        var catalog = new FakeCopilotCatalogPort();

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces), catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
            CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.MissingConnectionReference, failure.ErrorKind);
        Assert.Contains("msagent deployment connection add", failure.Remediation!, StringComparison.Ordinal);
        Assert.Equal(0, catalog.PublishCalls);
        Assert.Null(store.Read(workspace.Root).AgentDeployments[0].LastDeployedTime);
    }

    [Fact]
    public async Task Deploy_AReattach_NeverAppliesTheConflictGate()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("reattach", result.Action);
        Assert.Equal(1, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_ARetarget_NeverAppliesTheConflictGate()
    {
        var (workspace, store) = Registered(DeploymentStages.Dev);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { EnvironmentIdReturns = "env-elsewhere" };
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.Equal(1, workspaces.PushCalls);
    }

    [Theory]
    [InlineData(DeploymentStages.Dev)]
    [InlineData("DEV")]
    public async Task Deploy_ADevelopmentSlot_RefusesOnConflict(string stage)
    {
        var (workspace, store) = Registered(stage);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal(0, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_WhenTheCloudChangedATrackedComponent_RefusesEvenWithNoLocalChanges()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting", kind: CopilotChangeKinds.Updated));
        var catalog = new FakeCopilotCatalogPort();

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces), catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
            CancellationToken.None));

        Assert.Equal(CopilotErrorKinds.PushConflictsRequirePull, failure.ErrorKind);
        Assert.Contains("con_greeting", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Equal(0, catalog.PublishCalls);
        Assert.Null(store.Read(workspace.Root).AgentDeployments[0].LastDeployedTime);
    }

    [Fact]
    public async Task Deploy_WhenTheCloudOnlyAddedAComponent_StillDeploys()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("cat-new", kind: CopilotChangeKinds.Created));

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(1, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_WhenTheCloudChangedATrackedComponentWithOverwrite_Deploys()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting", kind: CopilotChangeKinds.Updated));

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None);

        Assert.Equal(1, workspaces.PushCalls);
        Assert.True(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_ANonDevelopmentSlot_StillDeploysDespiteCloudDrift()
    {
        var (workspace, store) = Registered(DeploymentStages.Prod, "env-1");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting", kind: CopilotChangeKinds.Updated));

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "prod" },
            CancellationToken.None);

        Assert.Equal(1, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_ADevelopmentSlot_WithOverwrite_Pushes()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None);

        Assert.Equal(1, workspaces.PushCalls);
        Assert.True(workspaces.LastPushOverwrite);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Deploy_ADevelopmentSlot_WithOverwriteAndNoConflict_WarnsAboutNothing()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None);

        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Deploy_ADevelopmentSlot_WithOverwrite_AsksThePortToOverwrite()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None);

        Assert.True(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_ADevelopmentSlot_WithoutOverwrite_DoesNotAskThePortToOverwrite()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.False(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_AProductionSlot_ClobbersOnConflict()
    {
        var (workspace, store) = Registered(DeploymentStages.Prod, "env-1");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "prod" },
            CancellationToken.None);

        Assert.Equal(1, workspaces.PushCalls);
        Assert.Equal(1, result.PushedComponentCount);
        Assert.True(workspaces.LastPushOverwrite);
    }

    [Fact]
    public async Task Deploy_WhenItCreatesTheCloudAgent_StillRefusesToOverwriteSharedEnvironmentVariables()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.True(result.TargetAgentCreated);
        Assert.True(workspaces.LastPushOverwrite);
        Assert.False(attach.LastCommand!.OverwriteSharedEnvironmentVariables);
        Assert.False(workspaces.LastPushOverwriteSharedEnvironmentVariables);
    }

    [Fact]
    public async Task Deploy_AProductionSlot_StillRefusesToOverwriteSharedEnvironmentVariables()
    {
        var (workspace, store) = Registered(DeploymentStages.Prod, "env-1");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "prod" },
            CancellationToken.None);

        Assert.True(workspaces.LastPushOverwrite);
        Assert.False(workspaces.LastPushOverwriteSharedEnvironmentVariables);
    }

    [Fact]
    public async Task Deploy_WithOverwrite_LetsTheAttachAndThePushOverwriteSharedEnvironmentVariables()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Overwrite = true },
            CancellationToken.None);

        Assert.True(attach.LastCommand!.OverwriteSharedEnvironmentVariables);
        Assert.True(workspaces.LastPushOverwriteSharedEnvironmentVariables);
    }

    [Theory]
    [InlineData(DeploymentStages.Dev, false, false)]
    [InlineData(DeploymentStages.Dev, true, true)]
    [InlineData(DeploymentStages.Prod, false, true)]
    public async Task Deploy_WhenItCreatesTheCloudAgent_LetsTheAttachAndThePushOverwriteCustomConnectorsOnlyWithOverwriteOrBeyondDev(string stage, bool overwrite, bool overwritesCustomConnectors)
    {
        var (workspace, store) = Registered(stage);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        var result = await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = stage, Overwrite = overwrite },
            CancellationToken.None);

        Assert.True(result.TargetAgentCreated);
        Assert.True(workspaces.LastPushOverwrite);
        Assert.Equal(overwritesCustomConnectors, attach.LastCommand!.OverwriteCustomConnectors);
        Assert.Equal(overwritesCustomConnectors, workspaces.LastPushOverwriteCustomConnectors);
    }

    [Fact]
    public async Task Deploy_WhenThePushRefusesToOverwriteSharedEnvironmentVariables_ReportsThatRefusalUnwrapped()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var refusal = CopilotStudioException.SharedEnvironmentVariablesRequireOverwrite(["cr9_shared"], ["environmentvariables/cr9_shared.mcs.yml"], "env-1");
        var workspaces = new FakeCopilotWorkspacePort { PushThrows = refusal };

        var failure = await Assert.ThrowsAsync<CopilotStudioException>(() => Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Same(refusal, failure);
    }

    [Fact]
    public async Task Deploy_ReportsTheFilesThePushUploaded()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true, UploadedFileNamesReturns = ["SKILL.md"] };

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(0, result.PushedComponentCount);
        Assert.Equal(1, result.UploadedFileCount);
    }

    [Fact]
    public async Task Deploy_ReportsOnlyTheComponentsTheServiceStoredAsPushed()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true, ComponentCountReturns = 1 };
        workspaces.LocalChanges.AddRange([CopilotTestFixtures.Change("con_greeting"), CopilotTestFixtures.Change("entity", componentType: "BotEntity"), CopilotTestFixtures.Change("icon", componentType: "update")]);

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(1, result.PushedComponentCount);
    }

    [Fact]
    public async Task Deploy_RecordsWhoDeployedOnTheDeployment()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        var deployment = store.Read(workspace.Root).AgentDeployments.Single();

        Assert.NotNull(deployment.LastDeployedBy);
        Assert.Equal(PrincipalObjectTypes.User, deployment.LastDeployedBy!.ObjectType);
    }

    [Fact]
    public async Task Deploy_RecordsWhoDeployedOnTheAgent()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        var agent = store.List(workspace.Root).Single();

        Assert.NotNull(agent.LastDeployedBy);
        Assert.Equal(agent.CreatedBy?.ObjectId ?? agent.LastDeployedBy!.ObjectId, agent.LastDeployedBy!.ObjectId);
    }

    [Fact]
    public async Task Deploy_BeforeItRuns_LeavesTheDeployerUnset()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;

        Assert.Null(store.List(workspace.Root).Single().LastDeployedBy);
        Assert.Null(store.Read(workspace.Root).AgentDeployments.Single().LastDeployedBy);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Deploy_AProductionSlot_NeedsNoOverwriteFlag()
    {
        var (workspace, store) = Registered(DeploymentStages.Prod, "env-1");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "prod", Overwrite = false },
            CancellationToken.None);

        Assert.Equal(1, workspaces.PushCalls);
        Assert.Equal("push", result.Action);
    }

    [Fact]
    public async Task Deploy_NeverClones()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };

        await Create(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(0, workspaces.CloneCalls);
    }

    [Fact]
    public async Task Deploy_WithoutPublish_ReportsTheContentAsADraft()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var catalog = new FakeCopilotCatalogPort();

        var result = await Create(store, Fresh(out var workspaces), Connecting(workspaces), catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.False(result.Published);
        Assert.Equal(0, catalog.PublishCalls);
    }

    [Fact]
    public async Task Deploy_WithPublish_PublishesAfterThePush()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.List(workspace.Root).Single() with { McsAgentId = "11111111-1111-1111-1111-111111111111" });
        var catalog = new FakeCopilotCatalogPort { ResolveReturns = "11111111-1111-1111-1111-111111111111" };
        catalog.PublishedOnSequence.Enqueue(null);
        catalog.PublishedOnSequence.Enqueue(ManagedAgentFixtures.Now);

        var result = await Create(store, Fresh(out var workspaces), Connecting(workspaces), catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
            CancellationToken.None);

        Assert.True(result.Published);
        Assert.Equal(1, catalog.PublishCalls);
    }

    [Theory]
    [InlineData(false, new[] { "Pushing changes" })]
    [InlineData(true, new[] { "Pushing changes", "Publishing" })]
    public async Task Deploy_ReportsEachStepOnTheStatusLine(bool publish, string[] expected)
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.List(workspace.Root).Single() with { McsAgentId = "11111111-1111-1111-1111-111111111111" });
        var catalog = new FakeCopilotCatalogPort { ResolveReturns = "11111111-1111-1111-1111-111111111111" };
        catalog.PublishedOnSequence.Enqueue(null);
        catalog.PublishedOnSequence.Enqueue(ManagedAgentFixtures.Now);
        var progress = new RecordingProgressStatus(shown: true);

        await Create(store, Fresh(out var workspaces), Connecting(workspaces), catalog, progress: progress).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = publish },
            CancellationToken.None);

        Assert.Equal(expected, progress.Reports);
    }

    [Fact]
    public async Task Deploy_AWithheldPublishIsNeverReportedAsAStep()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        workspaces.PushWarnings.Add("A component was refused: ExportKeyInvalidCreate on cre98_AgentC1.cr.WX3p-EQ4");
        var progress = new RecordingProgressStatus(shown: true);

        await Assert.ThrowsAsync<ManagedAgentException>(() =>
            Create(store, workspaces, Connecting(workspaces), progress: progress).DeployAsync(
                new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Publish = true },
                CancellationToken.None));

        Assert.Equal(["Pushing changes"], progress.Reports);
    }

    [Fact]
    public async Task Deploy_OfACliAgentWithADifferentSchemaName_IsRefusedBeforeAnyWrite()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);
        var catalog = new FakeCopilotCatalogPort();

        var failure = await Assert.ThrowsAsync<UsageException>(() => Create(store, workspaces, attach, catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", SchemaName = "foo_other" },
            CancellationToken.None));

        Assert.StartsWith("--schema-name foo_other cannot be used: settings.mcs.yml declares schema name con_agent", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, attach.Calls);
        Assert.Empty(catalog.ResolvedValues);
        Assert.Equal(0, catalog.GetAgentCalls);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Null(store.List(workspace.Root).Single().McsAgentId);
    }

    [Fact]
    public async Task Deploy_OfACliAgentWithItsOwnSchemaName_IsAccepted()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", SchemaName = " con_agent " },
            CancellationToken.None);

        Assert.Equal("con_agent", attach.LastCommand!.SchemaName);
    }

    [Fact]
    public async Task Deploy_OfAClassicAgent_OverridesTheSchemaName()
    {
        var (workspace, store) = Registered(classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        await Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", SchemaName = "foo_other" },
            CancellationToken.None);

        Assert.Equal("foo_other", attach.LastCommand!.SchemaName);
    }

    [Fact]
    public async Task Deploy_WhoseFirstPushFails_RecordsTheAgentItCreated()
    {
        var (workspace, store) = Registered(classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false, PushThrows = new InvalidOperationException("the connection was reset") };
        var attach = new RecordingAttachPort { SchemaNameReturns = "foo_assigned", OnAttach = () => workspaces.WorkspaceExists = true };

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", SchemaName = "foo_other" },
            CancellationToken.None));

        var agent = store.List(workspace.Root).Single();
        Assert.Equal("deploy-incomplete", failure.ErrorKind);
        Assert.Equal(attach.AgentId, agent.McsAgentId);
        Assert.Equal("foo_assigned", agent.McsSchemaName);
        Assert.Null(agent.LastDeployedBy);
        Assert.Null(store.Read(workspace.Root).AgentDeployments.Single().LastDeployedTime);
    }

    [Fact]
    public async Task Deploy_WhoseAttachAdoptsAnotherAgent_RecordsItBeforeThePush()
    {
        var (workspace, store) = Registered(classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.List(workspace.Root).Single() with { McsAgentId = "22222222-2222-2222-2222-222222222222" });
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false, PushThrows = new InvalidOperationException("the connection was reset") };
        var attach = new RecordingAttachPort { AgentCreated = false, OnAttach = () => workspaces.WorkspaceExists = true };

        await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal(attach.AgentId, store.List(workspace.Root).Single().McsAgentId);
    }

    [Fact]
    public async Task Deploy_WhoseAttachKeepsTheRecordedAgent_RecordsItOnlyAfterThePush()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.List(workspace.Root).Single() with { McsAgentId = "11111111-1111-1111-1111-111111111111" });
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = new RecordingAttachPort { AgentCreated = false, OnAttach = () => workspaces.WorkspaceExists = true };

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, attach, new FakeCopilotCatalogPort { ResolveReturns = attach.AgentId }, agents: new RefusingAgentRegistry(store)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal("deploy-recorded-nowhere", failure.ErrorKind);
        Assert.Contains("was pushed to env-1", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_WhenRecordingTheCreatedAgentFails_ReportsTheAgentAsRecordedNowhere()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, attach, agents: new RefusingAgentRegistry(store)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal("deploy-recorded-nowhere", failure.ErrorKind);
        Assert.Contains($"'con_agent' ({attach.AgentId}) was created or attached in env-1, and the custom connectors, connection references, workflows, and AI prompts its workspace declares may already be there", failure.Message, StringComparison.Ordinal);
        Assert.Contains("so its components were not pushed yet", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing was pushed", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was pushed to", failure.Message, StringComparison.Ordinal);
        Assert.Equal("Re-run `msagent agent deploy --deployment-name dev` to record the agent and push its content.", failure.Remediation);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Null(store.List(workspace.Root).Single().McsAgentId);
    }

    [Fact]
    public async Task Delete_WithDeleteDeployedMcsAgent_DeletesTheAgentAFailedFirstDeployCreated()
    {
        var (workspace, store) = Registered(classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false, PushThrows = new InvalidOperationException("the connection was reset") };
        var attach = Connecting(workspaces);
        await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", SchemaName = "foo_other" },
            CancellationToken.None));
        var catalog = new FakeCopilotCatalogPort { ResolveReturns = attach.AgentId };

        var result = await new AgentDeploymentDeleteService(ManagedAgentFixtures.AgentResolver(store), store, store, ManagedAgentFixtures.Resolver(), catalog, ManagedAgentFixtures.Identities(), new ScriptedConfirmationPrompt(), new AgentConfigLocator()).DeleteAsync(
            new AgentDeploymentDeleteRequest { AgentId = "agent-1", DeploymentName = "dev", DeleteDeployedMcsAgent = true },
            CancellationToken.None);

        Assert.Equal(["foo_other"], catalog.ResolvedValues);
        Assert.Equal(1, catalog.DeleteCalls);
        Assert.Equal(attach.AgentId, result.Deployments.Single().DeletedMcsAgentId);
    }

    [Fact]
    public async Task Deploy_OfANewAgentWithAnOverlongName_SendsNothing()
    {
        using var workspace = new TemporaryWorkspace(displayName: "Contoso Agent".PadRight(43, 'x'));
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = Connecting(workspaces);
        var catalog = new FakeCopilotCatalogPort();

        var failure = await Assert.ThrowsAsync<UsageException>(() => Create(store, workspaces, attach, catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal("The display name in settings.mcs.yml is 43 characters long; Copilot Studio allows at most 42.", failure.Message);
        Assert.Equal(0, attach.Calls);
        Assert.Empty(catalog.ResolvedValues);
        Assert.Equal(0, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_ToABoundAgentWithAnOverlongName_StillPushes()
    {
        using var workspace = new TemporaryWorkspace(displayName: "Contoso Agent".PadRight(43, 'x'));
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent());
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };

        var result = await Create(store, workspaces, new RecordingAttachPort()).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("push", result.Action);
        Assert.Equal(1, workspaces.PushCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Deploy_WithoutAResolvableDeployment_StopsBeforeCloudOrCacheChanges(bool hasDeployment, bool withSelector)
    {
        var (workspace, store) = Registered(withDeployment: hasDeployment);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        workspace.AddFile(Path.Combine(".mcs", "botdefinition.json"), "{\"source\":\"cloud\"}");
        var configuration = File.ReadAllBytes(workspace.ConfigPath);
        var cachePath = Path.Combine(workspace.Root, ".mcs", "botdefinition.json");
        var cache = File.ReadAllBytes(cachePath);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var attach = Connecting(workspaces);

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = withSelector ? "no-such-slot" : null },
            CancellationToken.None));

        Assert.Equal(withSelector ? "deployment-not-found" : hasDeployment ? "deployment-selector-required" : "deployment-records-empty", failure.ErrorKind);
        Assert.Contains(hasDeployment ? withSelector ? "no-such-slot" : "Available deployments: dev" : "no deployment records", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Equal(0, attach.Calls);
        Assert.Equal(configuration, File.ReadAllBytes(workspace.ConfigPath));
        Assert.Equal(cache, File.ReadAllBytes(cachePath));
    }

    [Fact]
    public async Task Deploy_ForANonMcsRecord_Fails()
    {
        using var workspace = new TemporaryWorkspace();
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var store = ManagedAgentFixtures.Store();
        store.Add(workspace.Root, ManagedAgentFixtures.Agent() with { AgentType = AgentTypes.CodeAgent });
        store.Add(workspace.Root, ManagedAgentFixtures.Deployment() with { AgentType = AgentTypes.CodeAgent });

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => Create(store, Fresh(out var workspaces, connected: true), Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None));

        Assert.Equal("not-an-mcs-agent", failure.ErrorKind);
    }

    private static ManagedAgentDeployService CreatePromotion(JsonAgentConfigStore store, FakeCopilotWorkspacePort workspaces, RecordingAttachPort attach, FakeCopilotCatalogPort? catalog = null, WorkflowActivationPass? activation = null)
    {
        attach.Connects ??= workspaces;

        return Create(store, workspaces, attach, catalog, activation, environments: ManagedAgentFixtures.ResolverFor("env-1", "env-test", "env-prod"));
    }

    private static FakeConnectionPort OneRunnableWorkflow(FakeCopilotWorkspacePort workspaces)
    {
        var connections = new FakeConnectionPort { OverlayActive = () => workspaces.OverlayActive };
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "11111111-1111-1111-1111-111111111111", DisplayName = "SubmitExpense", CanEnable = true });
        connections.ActivatedWorkflows.Add("SubmitExpense");

        return connections;
    }

    [Fact]
    public async Task Deploy_ToAnotherEnvironment_PromotesUnderAnOverlay()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        bool? overlayDuringAttach = null;
        var attach = new RecordingAttachPort { OnAttach = () => overlayDuringAttach = workspaces.OverlayActive };
        var connections = OneRunnableWorkflow(workspaces);

        var result = await CreatePromotion(store, workspaces, attach, activation: ManagedAgentFixtures.ActivationPass(connections)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test" },
            CancellationToken.None);

        Assert.Equal(ManagedAgentDeployResult.PromoteAction, result.Action);
        Assert.Equal(workspace.Root, attach.LastCommand!.ProjectDirectory);
        Assert.True(attach.LastCommand.AllowRetarget);
        Assert.True(Assert.Single(workspaces.Overlays).Disposed);
        Assert.True(overlayDuringAttach);
        Assert.Equal([true], workspaces.PushOverlayStates);
        Assert.NotEmpty(connections.OverlayStates);
        Assert.All(connections.OverlayStates, Assert.True);
        Assert.Equal(1, connections.ActivateCalls);
        Assert.Equal("env-1", result.WorkspaceEnvironmentId);
        Assert.Equal("env-test", result.TargetEnvironmentId);
        Assert.Equal(["env-test"], workspaces.PushedWorkspaces.Select(pushed => pushed.EnvironmentId));
        Assert.Equal("env-1", (await workspaces.ReadWorkspaceInfoAsync(workspace.Root, CancellationToken.None)).EnvironmentId);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("attach")]
    [InlineData("push")]
    [InlineData("cancellation")]
    public async Task Deploy_APromote_EndsItsOverlay(string outcome)
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { PushThrows = outcome == "push" ? new InvalidOperationException("the connection was reset") : null };
        var attach = new RecordingAttachPort
        {
            Throws = outcome switch
            {
                "attach" => new InvalidOperationException("the agent could not be created"),
                "cancellation" => new OperationCanceledException(),
                _ => null,
            },
        };

        var deploy = CreatePromotion(store, workspaces, attach).DeployAsync(new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test" }, CancellationToken.None);

        if (outcome == "success")
        {
            Assert.Equal(ManagedAgentDeployResult.PromoteAction, (await deploy).Action);
        }
        else
        {
            await Assert.ThrowsAnyAsync<Exception>(() => deploy);
        }

        Assert.True(Assert.Single(workspaces.Overlays).Disposed);
    }

    [Fact]
    public async Task Deploy_APromote_RecordsNoWorkflowState()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var fileSystem = new FakeCopilotFileSystem();
        var states = ManagedAgentFixtures.WorkflowStates(fileSystem);
        states.Write(workspace.Root, "env-test", new Dictionary<string, int> { ["11111111-1111-1111-1111-111111111111"] = WorkflowStateCache.Draft });
        var recorded = fileSystem.Files.ToDictionary();
        var connections = OneRunnableWorkflow(workspaces);

        await CreatePromotion(store, workspaces, new RecordingAttachPort(), activation: ManagedAgentFixtures.ActivationPass(connections, states)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test" },
            CancellationToken.None);

        Assert.Equal(1, connections.ActivateCalls);
        Assert.Equal(recorded, fileSystem.Files);
    }

    [Theory]
    [InlineData("never asked", false)]
    [InlineData("never asked", true)]
    [InlineData("reported though never asked", false)]
    [InlineData("reported though never asked", true)]
    [InlineData("echoed with a refusal", false)]
    [InlineData("echoed with a refusal", true)]
    public async Task Deploy_TrustsTheWorkspacesWorkflowStatesAndUnconfirmedReportsOnlyWhenItStandsForTheTarget(string report, bool promotes)
    {
        var (workspace, store) = promotes ? Registered(DeploymentStages.Test, "env-test") : Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = !promotes };
        var connections = OneRunnableWorkflow(workspaces);
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "22222222-2222-2222-2222-222222222222", DisplayName = "Escalate", CanEnable = report == "echoed with a refusal", ConnectionReferences = ["cr_teams"], IsActivatedLocally = true });
        if (report != "never asked")
        {
            connections.ActivatedWorkflows.Add("Escalate");
        }

        if (report == "echoed with a refusal")
        {
            connections.RefusedWorkflows.Add("The service refused to turn on Escalate.");
        }

        var result = await CreatePromotion(store, workspaces, promotes ? new RecordingAttachPort() : Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = promotes ? "test" : "dev" },
            CancellationToken.None);

        Assert.Equal(promotes ? ManagedAgentDeployResult.PromoteAction : "push", result.Action);
        Assert.Equal(promotes, result.Warnings.Contains("1 workflow is not running. Run `msagent deployment connection update` to see and fix them."));
    }

    [Theory]
    [InlineData("push")]
    [InlineData("reattach")]
    [InlineData("retarget")]
    public async Task Deploy_InPlace_BeginsNoOverlayAndRecordsWorkflowStates(string expectedAction)
    {
        var (workspace, store) = expectedAction == "retarget" ? Registered(DeploymentStages.Test, "env-test") : Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = expectedAction != "reattach" };
        var states = ManagedAgentFixtures.WorkflowStates();
        var connections = OneRunnableWorkflow(workspaces);

        var result = await CreatePromotion(store, workspaces, Connecting(workspaces), activation: ManagedAgentFixtures.ActivationPass(connections, states)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = expectedAction == "retarget" ? "test" : "dev", Retarget = expectedAction == "retarget" },
            CancellationToken.None);

        Assert.Equal(expectedAction, result.Action);
        Assert.Empty(workspaces.Overlays);
        Assert.Equal(WorkflowStateCache.Activated, states.Read(workspace.Root, result.TargetEnvironmentId)["11111111-1111-1111-1111-111111111111"]);
        Assert.Equal(result.TargetEnvironmentId, result.WorkspaceEnvironmentId);
    }

    [Fact]
    public async Task Deploy_APromote_RecordsTheDeployAsToday()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var attach = new RecordingAttachPort();

        await CreatePromotion(store, new FakeCopilotWorkspacePort(), attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test" },
            CancellationToken.None);

        var agent = store.List(workspace.Root).Single();
        var slot = store.Read(workspace.Root).AgentDeployments.Single();
        Assert.Equal(attach.AgentId, agent.McsAgentId);
        Assert.Equal("con_agent", agent.McsSchemaName);
        Assert.Equal(ManagedAgentFixtures.Now, slot.LastDeployedTime);
        Assert.NotNull(slot.LastDeployedBy);
        Assert.Equal(CopilotTestFixtures.DataverseOrganization, slot.DataverseUrl);
        Assert.Equal(attach.AgentId, slot.McsAgentId);
    }

    [Fact]
    public async Task Deploy_APromote_HonoursOverwrite()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = new RecordingAttachPort { AgentCreated = false };

        var result = await CreatePromotion(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", Overwrite = true },
            CancellationToken.None);

        Assert.Equal(ManagedAgentDeployResult.PromoteAction, result.Action);
        Assert.True(attach.LastCommand!.OverwriteSharedEnvironmentVariables);
        Assert.True(workspaces.LastPushOverwrite);
        Assert.True(workspaces.LastPushOverwriteSharedEnvironmentVariables);
    }

    [Theory]
    [InlineData("test", false, true)]
    [InlineData("test", true, false)]
    [InlineData("dev", true, true)]
    public async Task Deploy_ThatFindsTheAgentInTheTarget_NamesTheAdoptionUnlessAPromoteRedeploysItsSlot(string deploymentName, bool deployedBefore, bool namesTheAdoption)
    {
        var (workspace, store) = deploymentName == "test" ? Registered(DeploymentStages.Test, "env-test") : Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        store.Update(workspace.Root, store.List(workspace.Root).Single() with { McsSchemaName = "con_agent" });
        store.Update(workspace.Root, store.Read(workspace.Root).AgentDeployments.Single() with { LastDeployedTime = deployedBefore ? ManagedAgentFixtures.Now : null });
        var attach = new RecordingAttachPort { AgentId = "22222222-2222-2222-2222-222222222222", AgentCreated = false };

        var result = await CreatePromotion(store, new FakeCopilotWorkspacePort { WorkspaceExists = deploymentName == "test" }, attach, new FakeCopilotCatalogPort { ResolveReturns = "22222222-2222-2222-2222-222222222222" }).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = deploymentName, Overwrite = !deployedBefore },
            CancellationToken.None);

        Assert.Equal(deploymentName == "test" ? ManagedAgentDeployResult.PromoteAction : "reattach", result.Action);
        Assert.Equal("22222222-2222-2222-2222-222222222222", attach.LastCommand!.ExpectedAgentId);
        Assert.Equal(namesTheAdoption, result.Warnings.Any(warning => warning.Contains("adopted rather than duplicated", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Deploy_APromote_NeverAppliesTheConflictGate()
    {
        var (workspace, store) = Registered(DeploymentStages.Dev, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        workspaces.LocalChanges.Add(CopilotTestFixtures.Change("con_greeting"));
        workspaces.RemoteChanges.Add(CopilotTestFixtures.Change("con_greeting"));

        var result = await CreatePromotion(store, workspaces, new RecordingAttachPort()).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal(ManagedAgentDeployResult.PromoteAction, result.Action);
        Assert.Equal(1, workspaces.PushCalls);
    }

    [Fact]
    public async Task Deploy_APromoteTheServiceRenames_DeletesTheAgentAndStops()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = new RecordingAttachPort { SchemaNameReturns = "con_renamed" };
        var catalog = new FakeCopilotCatalogPort();
        var connections = OneRunnableWorkflow(workspaces);
        var configuration = File.ReadAllBytes(workspace.ConfigPath);

        var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => CreatePromotion(store, workspaces, attach, catalog, ManagedAgentFixtures.ActivationPass(connections)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", Publish = true },
            CancellationToken.None));

        Assert.Equal(ErrorCodes.Deployment.PromoteRenamedAgent, failure.ErrorCode);
        Assert.Equal("promote-renamed-agent", failure.ErrorKind);
        Assert.Contains("con_renamed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("con_agent", failure.Message, StringComparison.Ordinal);
        Assert.Contains("The new agent was deleted.", failure.Message, StringComparison.Ordinal);
        Assert.Contains("--retarget", failure.Remediation, StringComparison.Ordinal);
        Assert.Equal([attach.AgentId], catalog.DeletedAgentIds);
        Assert.Equal(["env-test"], catalog.DeletedIn);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Equal(0, connections.ReadCalls);
        Assert.Equal(0, catalog.PublishCalls);
        Assert.Equal(configuration, File.ReadAllBytes(workspace.ConfigPath));
        Assert.True(Assert.Single(workspaces.Overlays).Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deploy_APromoteWhoseRenamedAgentIsNotDeleted_KeepsTheRecord(bool cancelled)
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = new RecordingAttachPort { SchemaNameReturns = "con_renamed" };
        var catalog = new FakeCopilotCatalogPort { DeleteThrows = cancelled ? new OperationCanceledException() : new InvalidOperationException("the caller lacks the delete privilege") };
        var configuration = File.ReadAllBytes(workspace.ConfigPath);

        var deploy = CreatePromotion(store, workspaces, attach, catalog).DeployAsync(new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test" }, CancellationToken.None);

        if (cancelled)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => deploy);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => deploy);
            Assert.Equal(ErrorCodes.Deployment.PromoteRenamedAgent, failure.ErrorCode);
            Assert.Contains($"It could not be deleted (the caller lacks the delete privilege); delete agent {attach.AgentId} in Copilot Studio.", failure.Message, StringComparison.Ordinal);
        }

        Assert.Equal(configuration, File.ReadAllBytes(workspace.ConfigPath));
        Assert.Equal(0, workspaces.PushCalls);
        Assert.True(Assert.Single(workspaces.Overlays).Disposed);
    }

    [Fact]
    public async Task Deploy_APromoteTheServiceOnlyRecases_Proceeds()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var catalog = new FakeCopilotCatalogPort();

        var result = await CreatePromotion(store, new FakeCopilotWorkspacePort(), new RecordingAttachPort { SchemaNameReturns = "CON_AGENT" }, catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test" },
            CancellationToken.None);

        Assert.Equal(ManagedAgentDeployResult.PromoteAction, result.Action);
        Assert.Equal(0, catalog.DeleteCalls);
    }

    [Fact]
    public async Task Deploy_APromoteWithAnotherSchemaName_IsRefusedBeforeAnyCloudWrite()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test", classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = new RecordingAttachPort();
        var configuration = File.ReadAllBytes(workspace.ConfigPath);

        var failure = await Assert.ThrowsAsync<UsageException>(() => CreatePromotion(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", SchemaName = "foo_other" },
            CancellationToken.None));

        Assert.Contains("foo_other", failure.Message, StringComparison.Ordinal);
        Assert.Contains("con_agent", failure.Message, StringComparison.Ordinal);
        Assert.Contains("--retarget", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, attach.Calls);
        Assert.Empty(workspaces.Overlays);
        Assert.Equal(configuration, File.ReadAllBytes(workspace.ConfigPath));
    }

    [Fact]
    public async Task Deploy_APromoteWithTheWorkspacesSchemaNameInAnotherCase_Proceeds()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test", classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);

        var result = await CreatePromotion(store, new FakeCopilotWorkspacePort(), new RecordingAttachPort()).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", SchemaName = "CON_AGENT" },
            CancellationToken.None);

        Assert.Equal(ManagedAgentDeployResult.PromoteAction, result.Action);
    }

    [Fact]
    public async Task Deploy_WithRetarget_TakesTheNameTheServiceGives()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var catalog = new FakeCopilotCatalogPort();

        var result = await CreatePromotion(store, new FakeCopilotWorkspacePort(), new RecordingAttachPort { SchemaNameReturns = "con_renamed" }, catalog).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", Retarget = true },
            CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.Equal("con_renamed", store.List(workspace.Root).Single().McsSchemaName);
        Assert.Equal(0, catalog.DeleteCalls);
    }

    [Fact]
    public async Task Deploy_WithRetargetAndAnotherSchemaName_DeploysAsToday()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test", classic: true);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var attach = new RecordingAttachPort();

        var result = await CreatePromotion(store, new FakeCopilotWorkspacePort(), attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", SchemaName = "foo_other", Retarget = true },
            CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.Equal("foo_other", attach.LastCommand!.SchemaName);
    }

    [Fact]
    public async Task Deploy_WithRetarget_RetargetsInPlace()
    {
        var (workspace, store) = Registered(DeploymentStages.Test, "env-test");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();

        var result = await CreatePromotion(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "test", Retarget = true },
            CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.Empty(workspaces.Overlays);
        Assert.Equal("env-test", result.WorkspaceEnvironmentId);
    }

    [Fact]
    public async Task Deploy_WithRetargetToTheConnectedEnvironment_Pushes()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = new RecordingAttachPort();

        var result = await CreatePromotion(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Retarget = true },
            CancellationToken.None);

        Assert.Equal("push", result.Action);
        Assert.Equal(0, attach.Calls);
        Assert.Empty(workspaces.Overlays);
    }

    [Theory]
    [InlineData(DeploymentStages.Dev, "env-1", false, "reattach", false, "env-1")]
    [InlineData(DeploymentStages.Test, "env-test", false, ManagedAgentDeployResult.PromoteAction, true, null)]
    [InlineData(DeploymentStages.Test, "env-test", true, "reattach", false, "env-test")]
    public async Task Deploy_AnUnconnectedWorkspace_ConnectsOnlyAtHomeOrWithRetarget(string stage, string environmentId, bool retarget, string expectedAction, bool overlaid, string? expectedWorkspaceEnvironmentId)
    {
        var (workspace, store) = Registered(stage, environmentId);
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };

        var result = await CreatePromotion(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = stage, Retarget = retarget },
            CancellationToken.None);

        Assert.Equal(expectedAction, result.Action);
        Assert.Equal(overlaid, workspaces.Overlays.Count == 1);
        Assert.Equal(expectedWorkspaceEnvironmentId, result.WorkspaceEnvironmentId);
    }

    [Fact]
    public async Task Deploy_AConnectionNamingNoEnvironment_IsRepairedInPlaceAtHome()
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { EnvironmentIdReturns = string.Empty };

        var result = await CreatePromotion(store, workspaces, Connecting(workspaces)).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev" },
            CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.Empty(workspaces.Overlays);
        Assert.Equal("env-1", result.WorkspaceEnvironmentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deploy_HomeFromAWorkspaceConnectedElsewhere_MovesItBackInPlace(bool retarget)
    {
        var (workspace, store) = Registered();
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { EnvironmentIdReturns = "env-test" };
        var attach = Connecting(workspaces);

        var result = await CreatePromotion(store, workspaces, attach).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "dev", Retarget = retarget },
            CancellationToken.None);

        Assert.Equal("retarget", result.Action);
        Assert.True(attach.LastCommand!.AllowRetarget);
        Assert.Equal("env-1", result.WorkspaceEnvironmentId);
        Assert.Empty(workspaces.Overlays);
    }

    [Fact]
    public async Task Deploy_FromAWorkspaceConnectedElsewhere_ToAThirdEnvironment_Promotes()
    {
        var (workspace, store) = Registered(DeploymentStages.Prod, "env-prod");
        using var _ = workspace;
        using var scope = new CurrentDirectoryScope(workspace.Root);
        var workspaces = new FakeCopilotWorkspacePort { EnvironmentIdReturns = "env-test" };

        var result = await CreatePromotion(store, workspaces, new RecordingAttachPort()).DeployAsync(
            new ManagedAgentDeployRequest { AgentId = "agent-1", DeploymentName = "prod" },
            CancellationToken.None);

        Assert.Equal(ManagedAgentDeployResult.PromoteAction, result.Action);
        Assert.Equal("env-test", result.WorkspaceEnvironmentId);
        Assert.Equal("env-prod", result.TargetEnvironmentId);
    }
}

internal sealed class RefusingAgentRegistry(IManagedAgentRegistry inner) : IManagedAgentRegistry
{
    public IReadOnlyList<ManagedAgentRecord> List(string projectDirectory) => inner.List(projectDirectory);

    public ManagedAgentRecord Add(string projectDirectory, ManagedAgentRecord record) => inner.Add(projectDirectory, record);

    public ManagedAgentRecord Update(string projectDirectory, ManagedAgentRecord record) => throw new IOException("the configuration file is locked by another process");

    public int RemoveWithDeployments(string projectDirectory, string agentId, string expectedETag) => throw new IOException("the configuration file is locked by another process");
}

using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Tests.Copilot;
using Microsoft.Agents.Hosting.Cli.CopilotStudio;

namespace Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

[Collection("CurrentDirectory")]
public sealed class ProfilePrincipalPreflightTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "resource-preflight-" + Guid.NewGuid().ToString("N"));

    public ProfilePrincipalPreflightTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    internal static async Task<(CopilotEnvironmentResolver Environments, ManagedAgentPrincipalResolver Principals, RecordingTokenProvider Tokens)> ContextAsync(
        AuthPrincipalType mode, string? oid = "11111111-2222-3333-4444-555555555555",
        IEnvironmentClient? inventory = null, ICopilotEnvironmentIdentityPort? identity = null, bool dataverseCoordinates = true,
        InMemoryAuthProfileStore? profileStore = null)
    {
        var profile = new AuthProfile
        {
            ProfileId = "captured-a", Revision = 17, AccountKey = "other-home-oid.home-tenant",
            Username = "operator@contoso.com", TenantId = EnvironmentFixtures.ContosoTenant,
            PrincipalType = mode, ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
            DefaultEnvironment = EnvironmentFixtures.Selection() with
            {
                InstanceUrl = dataverseCoordinates ? CopilotTestFixtures.DataverseOrganization : null,
            },
        };
        var profiles = profileStore ?? new InMemoryAuthProfileStore();
        await profiles.UpsertAsync(profile, default);
        var selection = EnvironmentFixtures.Service(
            inventory ?? new FakeEnvironmentClient(EnvironmentFixtures.Environment("env-1", instanceUrl: CopilotTestFixtures.DataverseOrganization)),
            new InMemoryEnvironmentSelectionStore(), profiles);
        var environments = new CopilotEnvironmentResolver(selection, PowerPlatformCloudMap.ForCloud(CloudInstance.Public),
            identity ?? new RecordingEnvironmentIdentity());
        var tokens = new RecordingTokenProvider
        {
            AccessTokenReturns = FakeJwt.Create(tenantId: profile.TenantId,
                scopes: mode == AuthPrincipalType.User ? PowerPlatformApiPermissions.AppsRead : null, objectId: oid),
        };
        return (environments, new ManagedAgentPrincipalResolver(profiles, tokens), tokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServicePrincipalActivationPreservesBindingsAndNeverSelectsUserConnections(bool preBound)
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var environment = await environments.ResolveAsync("env-1", default);
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail", preBound ? "connection-1" : null,
            ManagedAgentFixtures.Candidate("connection-1", owner: "operator@contoso.com")));
        connections.Workflows.Add(new CopilotWorkflowView
        {
            WorkflowId = "workflow-1", DisplayName = "Send mail", CanEnable = preBound, ConnectionReferences = ["cr_mail"],
        });
        connections.ActivatedWorkflows.Add("Send mail");
        var activation = new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals);

        var outcome = await activation.RunAsync(environment, _root, true, true, ManagedAgentFixtures.UpdateCommand, default);

        Assert.Equal(0, connections.BindCalls);
        Assert.Equal(preBound ? 0 : 1, outcome.UnboundConnectionCount);
        Assert.Equal(preBound ? 1 : 0, connections.StateChanges.Count);
        Assert.Equal(preBound, outcome.Activated.Contains("Send mail"));
        string[] expected = preBound ? [] : [$"1 workflow is not running and 1 connection reference is not bound: cr_mail. Run `{ManagedAgentFixtures.UpdateCommand}` with a user profile to see and fix them."];
        Assert.Equal(expected, outcome.Warnings);
    }

    [Fact]
    public async Task ServicePrincipalActivationNamesEveryReferenceStillNeedingABindingWithTheUserProfileCommand()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var environment = await environments.ResolveAsync("env-1", default);
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail"));
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_teams", "shared_teams"));
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_users", "shared_office365users") with { EndUserCredentialsOnly = true });

        var outcome = await new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals).RunAsync(environment, _root, true, true, ManagedAgentFixtures.UpdateCommand, default);

        Assert.Equal([$"2 connection references are not bound: cr_mail, cr_teams. Run `{ManagedAgentFixtures.UpdateCommand}` with a user profile to see and fix them."], outcome.Warnings);
        Assert.Equal(2, outcome.UnboundConnectionCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServicePrincipalActivationFailureAsksForAUserProfileOnlyForTheReferencesLeftUnbound(bool readFails)
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var environment = await environments.ResolveAsync("env-1", default);
        var connections = new FakeConnectionPort
        {
            ReadThrows = readFails ? new InvalidOperationException("Catalog access denied.") : null,
            ActivateThrows = readFails ? null : new InvalidOperationException("Catalog access denied."),
        };
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail"));
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "workflow-1", DisplayName = "Send mail", CanEnable = true });

        var outcome = await new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals).RunAsync(environment, _root, true, true, ManagedAgentFixtures.UpdateCommand, default);

        const string failure = "The workflows could not be activated after the push: Catalog access denied. Resolve the cause, then deploy again.";
        string[] expected = readFails ? [failure] : [failure, $"1 connection reference is not bound: cr_mail. Run `{ManagedAgentFixtures.UpdateCommand}` with a user profile to see and fix them."];
        Assert.True(outcome.Failed);
        Assert.Equal(expected, outcome.Warnings);
        Assert.Equal(readFails ? 0 : 1, outcome.UnboundConnectionCount);
    }

    [Fact]
    public async Task ServicePrincipalActivationWithoutAnUpdateCommandStillAsksForAUserProfile()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var environment = await environments.ResolveAsync("env-1", default);
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail"));

        var outcome = await new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals).RunAsync(environment, _root, true, true, default);

        Assert.Equal(["1 connection reference is not bound: cr_mail. Run `msagent deployment connection update` with a user profile to see and fix them."], outcome.Warnings);
    }

    [Fact]
    public async Task ServicePrincipalActivationWithEveryReferenceBoundAsksForTheCauseToBeResolvedRatherThanForAUserProfile()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var environment = await environments.ResolveAsync("env-1", default);
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail", "connection-1", ManagedAgentFixtures.Candidate("connection-1", owner: "operator@contoso.com")));
        connections.Workflows.Add(new CopilotWorkflowView { WorkflowId = "workflow-1", DisplayName = "Send mail", CanEnable = true, ConnectionReferences = ["cr_mail"] });
        connections.RefusedWorkflows.Add("Send mail could not be activated.");

        var outcome = await new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals).RunAsync(environment, _root, true, true, ManagedAgentFixtures.UpdateCommand, default);

        Assert.Equal(["1 workflow is not running. Resolve the cause, then deploy again.", "Send mail could not be activated."], outcome.Warnings);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, "catalog")]
    [InlineData(true, false, "catalog")]
    [InlineData(false, false, "activation")]
    [InlineData(true, false, "activation")]
    [InlineData(false, false, "refused")]
    [InlineData(true, false, "refused")]
    [InlineData(false, false, "unbound")]
    [InlineData(true, false, "unbound")]
    [InlineData(false, false, "end-user")]
    [InlineData(true, false, "end-user")]
    [InlineData(true, false, "cancel")]
    public async Task ServicePrincipalDeployUsesStoredTargetAndCheckedActorWithoutInventory(bool publish, bool identityRejected, string? activationFailure)
    {
        var profiles = new InMemoryAuthProfileStore();
        var inventory = new FakeEnvironmentClient();
        var identity = new RecordingEnvironmentIdentity
        {
            Failure = identityRejected ? new EndpointTrustException("The organization belongs to another environment.") : null,
            OnVerify = target => profiles.UpsertAsync(target.Context!.Profile with
            {
                ProfileId = "other", AccountKey = "other", TenantId = EnvironmentFixtures.FabrikamTenant,
            }, default).GetAwaiter().GetResult(),
        };
        var (environments, principals, tokens) = await ContextAsync(AuthPrincipalType.ServicePrincipal,
            inventory: inventory, identity: identity, profileStore: profiles);
        File.WriteAllText(Path.Combine(_root, AgentConfigLocator.ProjectSettingsFileName), "schemaName: con_agent\ndisplayName: Example\n");
        var config = ManagedAgentFixtures.Store();
        config.Add(_root, ManagedAgentFixtures.Agent());
        ((IAgentDeploymentRegistry)config).Add(_root, ManagedAgentFixtures.Deployment() with
        {
            DataverseUrl = CopilotTestFixtures.DataverseOrganization,
        });
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var catalog = new FakeCopilotCatalogPort { ResolveReturns = "agent-1" };
        catalog.PublishedOnSequence.Enqueue(null);
        catalog.PublishedOnSequence.Enqueue(ManagedAgentFixtures.Now);
        var locator = CopilotTestFixtures.Locator(workspaces, new SystemCopilotFileSystem());
        var connections = new FakeConnectionPort
        {
            ReadThrows = activationFailure == "catalog" ? new InvalidOperationException("Catalog access denied.") : null,
            ActivateThrows = activationFailure switch
            {
                "activation" => new InvalidOperationException("Activation access denied."),
                "cancel" => new OperationCanceledException(),
                _ => null,
            },
        };
        if (activationFailure is not null)
        {
            connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail",
                activationFailure is "unbound" or "end-user" ? null : "connection-1",
                ManagedAgentFixtures.Candidate("connection-1", owner: "operator@contoso.com")) with { EndUserCredentialsOnly = activationFailure == "end-user" });
            if (activationFailure != "end-user")
                connections.Workflows.Add(new CopilotWorkflowView
                {
                    WorkflowId = "workflow-1", DisplayName = "Send mail",
                    CanEnable = activationFailure != "unbound", ConnectionReferences = ["cr_mail"],
                });
            if (activationFailure == "refused")
                connections.RefusedWorkflows.Add("Send mail could not be activated.");
        }
        var activation = new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals);
        var service = new ManagedAgentDeployService(ManagedAgentFixtures.AgentResolver(config), config, config,
            environments, locator, new CopilotWorkspaceService(workspaces, locator), ManagedAgentFixtures.Identities(),
            new RecordingAttachPort(), catalog,
            new CopilotCatalogService(catalog, environments, locator, new FixedClock(ManagedAgentFixtures.Now), (_, _) => Task.CompletedTask),
            principals, activation, ManagedAgentFixtures.AgentNames(), new FixedClock(ManagedAgentFixtures.Now));

        var request = new ManagedAgentDeployRequest
        {
            Project = _root, AgentId = "agent-1", DeploymentName = "dev", Publish = publish,
        };
        if (identityRejected)
        {
            var before = File.ReadAllText(new AgentConfigLocator().ConfigFilePath(_root));

            await Assert.ThrowsAsync<EndpointTrustException>(() => service.DeployAsync(request, default));

            Assert.Single(identity.Targets);
            Assert.Equal(0, workspaces.PushCalls);
            Assert.Equal(0, catalog.GetAgentCalls);
            Assert.Equal(0, catalog.PublishCalls);
            Assert.Equal(before, File.ReadAllText(new AgentConfigLocator().ConfigFilePath(_root)));
            return;
        }

        if (activationFailure == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DeployAsync(request, default));
            Assert.Equal(0, catalog.PublishCalls);
            Assert.Equal(0, connections.BindCalls);
            return;
        }

        var servicePrincipalWarning = $"1 workflow is not running and 1 connection reference is not bound: cr_mail. Run `msagent deployment connection update --project {Core.CommandLineArgument.Quote(_root)} --agent-id agent-1 --deployment-id slot-1` with a user profile to see and fix them.";
        if (publish && activationFailure is not null and not "end-user")
        {
            var failure = await Assert.ThrowsAsync<ManagedAgentException>(() => service.DeployAsync(request, default));
            Assert.Equal(1, workspaces.PushCalls);
            Assert.Equal(0, catalog.PublishCalls);
            Assert.Equal(0, connections.BindCalls);
            Assert.Contains("which needs a user profile", failure.Remediation, StringComparison.Ordinal);
            Assert.Equal(activationFailure == "unbound", failure.Message.Contains(servicePrincipalWarning, StringComparison.Ordinal));
            return;
        }

        var result = await service.DeployAsync(request, default);

        Assert.Equal(publish, result.Published);
        Assert.Equal(activationFailure is not null and not "end-user", result.Warnings.Count > 0);
        Assert.Equal(activationFailure == "unbound", result.Warnings.Contains(servicePrincipalWarning));
        Assert.Equal(activationFailure == "unbound" ? 1 : 0, result.UnboundConnectionCount);
        Assert.Equal(0, connections.BindCalls);
        Assert.Equal(0, inventory.ListCalls);
        Assert.Single(identity.Targets);
        Assert.Single(tokens.Resources);
        Assert.Equal(publish ? 1 : 0, catalog.PublishCalls);
        Assert.All(catalog.PublishedTargets, target =>
        {
            Assert.Equal("captured-a", target.Context?.Profile.ProfileId);
            Assert.Equal(EnvironmentFixtures.ContosoTenant, target.TenantId);
            Assert.True(target.DataverseIdentityVerified);
        });
        Assert.True(Assert.Single(workspaces.PushedWorkspaces).Context?.Profile.PrincipalType == AuthPrincipalType.ServicePrincipal);
        Assert.Equal("ServicePrincipal", config.List(_root).Single().LastDeployedBy?.ObjectType);
        Assert.Equal("11111111-2222-3333-4444-555555555555", config.List(_root).Single().LastDeployedBy?.ObjectId);
    }

    [Theory]
    [InlineData(AgentTypes.McsAgent, "explicit", true)]
    [InlineData(AgentTypes.McsAgent, "explicit", false)]
    [InlineData(AgentTypes.McsAgent, "default", true)]
    [InlineData(AgentTypes.McsAgent, "default", false)]
    [InlineData(AgentTypes.McsAgent, "tenant", true)]
    [InlineData(AgentTypes.McsWorkflow, "explicit", true)]
    [InlineData(AgentTypes.McsWorkflow, "explicit", false)]
    [InlineData(AgentTypes.McsWorkflow, "default", true)]
    [InlineData(AgentTypes.McsWorkflow, "default", false)]
    [InlineData(AgentTypes.McsWorkflow, "tenant", true)]
    public async Task ServicePrincipalListIsRejectedBeforeInventoryTokensOrCatalog(string agentType, string scope, bool coordinates)
    {
        var inventory = new FakeEnvironmentClient();
        var (environments, _, tokens) = await ContextAsync(AuthPrincipalType.ServicePrincipal,
            inventory: inventory, dataverseCoordinates: coordinates);
        var config = ManagedAgentFixtures.Store();
        var catalog = new FakeCopilotCatalogPort();
        var workflows = new FakeWorkflowStorePort();
        var service = new ManagedAgentListService(environments, catalog, workflows,
            ManagedAgentFixtures.AgentResolver(config), new AgentConfigLocator(), ManagedAgentFixtures.Identities(), config, config,
            CopilotTestFixtures.Locator(new FakeCopilotWorkspacePort { WorkspaceExists = coordinates }, new SystemCopilotFileSystem()));

        var failure = await Assert.ThrowsAnyAsync<AgentHostingException>(() => service.ListAsync(new ManagedAgentListRequest
        {
            Project = _root, EnvironmentId = scope == "explicit" ? "env-1" : null,
            Tenant = scope == "tenant", AgentType = agentType,
        }, default));

        Assert.Equal(ExitCodes.Usage, failure.ExitCode);
        Assert.Equal(ErrorCodes.Authentication.UserPrincipalRequired, failure.ErrorCode);
        Assert.Equal("user-principal-required", failure.ErrorKind);
        Assert.Equal("This operation requires a user authentication profile", failure.Message);
        Assert.Equal(0, inventory.ListCalls);
        Assert.Empty(tokens.Resources);
        Assert.Empty(catalog.RequestedMaximumCounts);
        Assert.Empty(workflows.Calls);
    }

    [Fact]
    public async Task UserListReusesConnectedWorkspaceWithoutInventory()
    {
        var inventory = new FakeEnvironmentClient();
        var (environments, _, tokens) = await ContextAsync(AuthPrincipalType.User,
            inventory: inventory, dataverseCoordinates: false);
        var config = ManagedAgentFixtures.Store();
        var catalog = new FakeCopilotCatalogPort();
        var service = new ManagedAgentListService(environments, catalog, new FakeWorkflowStorePort(),
            ManagedAgentFixtures.AgentResolver(config), new AgentConfigLocator(), ManagedAgentFixtures.Identities(), config, config,
            CopilotTestFixtures.Locator(new FakeCopilotWorkspacePort { WorkspaceExists = true }, new SystemCopilotFileSystem()));

        var result = await service.ListAsync(new ManagedAgentListRequest { Project = _root, EnvironmentId = "env-1" }, default);

        Assert.Equal("env-1", result.EnvironmentId);
        Assert.Single(catalog.RequestedMaximumCounts);
        Assert.Equal(0, inventory.ListCalls);
        Assert.Empty(tokens.Resources);
    }

    [Theory]
    [InlineData("update", true)]
    [InlineData("update", false)]
    [InlineData("add-reference", true)]
    [InlineData("remove-reference", true)]
    [InlineData("show", true)]
    public async Task ConnectionWritesVerifyRecordedOrganizationBeforeMutation(string operation, bool rejectIdentity)
    {
        var identity = new RecordingEnvironmentIdentity
        {
            Failure = rejectIdentity ? new EndpointTrustException("The organization belongs to another environment.") : null,
        };
        var inventory = new FakeEnvironmentClient();
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.User,
            identity: identity, inventory: inventory, dataverseCoordinates: false);
        File.WriteAllText(Path.Combine(_root, AgentConfigLocator.ProjectSettingsFileName), "schemaName: con_agent\ndisplayName: Example\n");
        var config = ManagedAgentFixtures.Store();
        config.Add(_root, ManagedAgentFixtures.Agent());
        var promotion = operation == "update";
        ((IAgentDeploymentRegistry)config).Add(_root, ManagedAgentFixtures.Deployment(
            name: promotion ? "test" : "dev",
            environmentId: promotion ? "11111111-2222-3333-4444-555555555555" : "env-1") with
        {
            DataverseUrl = promotion ? "https://fabrikam.crm.dynamics.com/" : CopilotTestFixtures.DataverseOrganization,
        });
        var targets = ManagedAgentFixtures.ConnectionResolver(config,
            new FakeCopilotCatalogPort { ResolveReturns = "agent-1" }, environments: environments);
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail", null,
            ManagedAgentFixtures.Candidate("connection-1", owner: "operator@contoso.com")));
        connections.Workflows.Add(new CopilotWorkflowView
        {
            WorkflowId = "workflow-1", DisplayName = "Send mail", CanEnable = true, ConnectionReferences = ["cr_mail"],
        });
        var catalog = new FakeConnectorCatalogPort();
        catalog.Connectors.Add(new CopilotConnectorInfo { InternalId = "shared_mail", DisplayName = "Mail" });
        var prompt = new ScriptedSelectionPrompt();
        var coordinator = new ConnectionBindingCoordinator(prompt,
            new ConnectionCreationFlow(ManagedAgentFixtures.ConnectorReadiness(catalog), new ScriptedConsentFlow { Throws = true }));
        var states = ManagedAgentFixtures.WorkflowStates();
        Task ExecuteAsync() => operation switch
        {
            "update" => new AgentDeploymentConnectionService(targets, connections, coordinator, prompt, states,
                principals, CoreServicesClusterCategory.Prod).UpdateAsync(new AgentDeploymentConnectionRequest
                {
                    Project = _root, AgentId = "agent-1", DeploymentName = "test", NonInteractive = true,
                }, default),
            "add-reference" => new AgentDeploymentConnectionReferenceCreateService(targets, new ConnectorResolver(catalog),
                connections, coordinator, principals).CreateAsync(new AgentDeploymentConnectionReferenceCreateRequest
                {
                    Project = _root, AgentId = "agent-1", DeploymentName = "dev", Connector = "shared_mail", NonInteractive = true,
                }, default),
            "remove-reference" => new AgentDeploymentConnectionRemoveService(new ConnectionTargetResolver(targets, environments),
                new ConnectorResolver(catalog), connections, new FakeConnectionLifecyclePort(),
                new ScriptedConfirmationPrompt { Outcome = ConfirmationOutcome.Confirmed }).RemoveAsync(
                new AgentDeploymentConnectionRemoveRequest
                {
                    Project = _root, AgentId = "agent-1", DeploymentName = "dev", ConnectionReference = "cr_mail",
                }, default),
            _ => new AgentDeploymentConnectionReader(targets, connections, states, CoreServicesClusterCategory.Prod).ShowAsync(
                new AgentDeploymentConnectionShowRequest { Project = _root, AgentId = "agent-1", DeploymentName = "dev" }, default),
        };

        if (rejectIdentity && operation != "show")
        {
            await Assert.ThrowsAsync<EndpointTrustException>(ExecuteAsync);
            Assert.Equal(0, connections.BindCalls);
            Assert.Equal(0, connections.ActivateCalls);
            Assert.Empty(connections.CreatedReferenceConnectors);
            Assert.Empty(connections.RemovedReferenceNames);
        }
        else
        {
            await ExecuteAsync();
        }

        Assert.Equal(operation == "show" ? 0 : 1, identity.Targets.Count);
        Assert.Equal(0, inventory.ListCalls);
    }

    [Fact]
    public async Task ServicePrincipalCanRegisterAndPullAConnectedWorkspaceWithoutInventory()
    {
        using var workspace = new TemporaryWorkspace();
        var inventory = new FakeEnvironmentClient();
        var (environments, _, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal, inventory: inventory, dataverseCoordinates: false);
        var config = ManagedAgentFixtures.Store();
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var locator = CopilotTestFixtures.Locator(workspaces, new SystemCopilotFileSystem());
        var init = new ManagedAgentInitService(config, new AgentConfigLocator(), locator, environments, ManagedAgentFixtures.Identities());

        var registered = await init.InitAsync(new ManagedAgentInitRequest { McsAgentSource = workspace.Root, Name = "Example" }, default);
        await new ManagedAgentPullService(ManagedAgentFixtures.AgentResolver(config), locator,
            new CopilotWorkspaceService(workspaces, locator), environments).PullAsync(
            new ManagedAgentPullRequest { Project = workspace.Root, AgentId = registered.AgentId }, default);

        Assert.Equal(1, workspaces.PullCalls);
        Assert.Equal(0, inventory.ListCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WorkloadCreateAndCloneFailBeforeScaffoldDownloadOrRegistration(bool workflow, bool clone)
    {
        var (environments, principals, tokens) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var config = ManagedAgentFixtures.Store();
        var catalog = new FakeCopilotCatalogPort();
        var workspaces = new FakeCopilotWorkspacePort();
        var scaffold = new RecordingScaffoldPort();
        var workflows = new FakeWorkflowStorePort();
        var workflowScaffold = new FakeWorkflowScaffoldPort();
        var request = new ManagedAgentCreateRequest
        {
            Name = "Example", Description = "Example agent", InitialPrompt = "Help the user.",
            AgentType = workflow ? AgentTypes.McsWorkflow : AgentTypes.McsAgent,
            Project = _root, EnvironmentId = "env-1",
            CloneEnvironmentId = clone ? "env-1" : null,
            CloneAgentId = clone && !workflow ? "11111111-2222-3333-4444-555555555555" : null,
            CloneWorkflowId = clone && workflow ? "11111111-2222-3333-4444-555555555555" : null,
        };
        var registrar = new HomeDeploymentRegistrar(config, config);
        if (workflow)
        {
            var service = new WorkflowCreateService(environments, config, registrar, workflows, workflowScaffold,
                new AgentConfigLocator(), principals, new FakeWorkflowWorkspacePort());
            var failure = await Assert.ThrowsAnyAsync<AgentHostingException>(() => service.CreateAsync(request, default));
            Assert.IsType<UserPrincipalRequiredException>(failure);
        }
        else
        {
            var service = new ManagedAgentCreateService(
                new CopilotScaffoldService(scaffold, new CopilotSchemaName(new SyncNamingRulesAdapter()), new SystemCopilotFileSystem()),
                environments, catalog, config, registrar, ManagedAgentFixtures.Materialiser(workspaces),
                new AgentConfigLocator(), ManagedAgentFixtures.Identities(), principals, workspaces,
                ManagedAgentFixtures.AgentNames(), new SyncNamingRulesAdapter());
            var failure = await Assert.ThrowsAnyAsync<AgentHostingException>(() => service.CreateAsync(request, default));
            Assert.IsType<UserPrincipalRequiredException>(failure);
        }
        Assert.Null(scaffold.LastCommand);
        Assert.Empty(workflowScaffold.Calls);
        Assert.Empty(workflows.Calls);
        Assert.Equal(0, workspaces.CloneCalls);
        Assert.Equal(0, catalog.GetAgentCalls);
        Assert.Empty(config.List(_root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        Assert.Empty(tokens.Resources);
    }

    [Theory]
    [InlineData(AuthPrincipalType.User, null)]
    public async Task AgentDeployFailsBeforeAttachPushCatalogOrRegistration(AuthPrincipalType mode, string? oid)
    {
        var (environments, principals, _) = await ContextAsync(mode, oid);
        File.WriteAllText(Path.Combine(_root, AgentConfigLocator.ProjectSettingsFileName), "schemaName: con_agent\ndisplayName: Example\n");
        var config = ManagedAgentFixtures.Store();
        config.Add(_root, ManagedAgentFixtures.Agent());
        ((IAgentDeploymentRegistry)config).Add(_root, ManagedAgentFixtures.Deployment());
        var before = File.ReadAllText(new AgentConfigLocator().ConfigFilePath(_root));
        var workspaces = new FakeCopilotWorkspacePort();
        var attach = new RecordingAttachPort();
        var catalog = new FakeCopilotCatalogPort();
        var locator = CopilotTestFixtures.Locator(workspaces, new FakeCopilotFileSystem());
        var service = new ManagedAgentDeployService(ManagedAgentFixtures.AgentResolver(config), config, config,
            environments, locator, new CopilotWorkspaceService(workspaces, locator), ManagedAgentFixtures.Identities(),
            attach, catalog, new CopilotCatalogService(catalog, environments, locator, new FixedClock(ManagedAgentFixtures.Now)),
            principals, ManagedAgentFixtures.ActivationPass(), ManagedAgentFixtures.AgentNames(),
            new FixedClock(ManagedAgentFixtures.Now));

        var failure = await Assert.ThrowsAnyAsync<AgentHostingException>(() =>
            service.DeployAsync(new ManagedAgentDeployRequest { Project = _root, AgentId = "agent-1", DeploymentName = "dev" }, default));

        Assert.IsType(mode == AuthPrincipalType.User ? typeof(TokenClaimException) : typeof(UserPrincipalRequiredException), failure);
        Assert.Equal(0, attach.Calls);
        Assert.Equal(0, workspaces.PushCalls);
        Assert.Equal(0, catalog.GetAgentCalls);
        Assert.Equal(before, File.ReadAllText(new AgentConfigLocator().ConfigFilePath(_root)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServicePrincipalWorkflowDeployRecordsItsCheckedActor(bool identityRejected)
    {
        var identity = new RecordingEnvironmentIdentity
        {
            Failure = identityRejected ? new EndpointTrustException("The organization belongs to another environment.") : null,
        };
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal, identity: identity);
        var config = ManagedAgentFixtures.Store();
        var id = WorkflowFixtures.Write(_root, "Example");
        config.Add(_root, WorkflowFixtures.Record(workflowId: id.ToString()));
        ((IAgentDeploymentRegistry)config).Add(_root, WorkflowFixtures.Deployment());
        var store = new FakeWorkflowStorePort();
        var states = ManagedAgentFixtures.WorkflowStates(new FakeCopilotFileSystem());
        var service = new WorkflowDeployService(new WorkflowProjectResolver(ManagedAgentFixtures.AgentResolver(config),
            new AgentConfigLocator(), environments, new FakeWorkflowWorkspacePort()), config, config, store,
            ManagedAgentFixtures.ActivationPass(), states, principals, new FixedClock(ManagedAgentFixtures.Now));

        var request = new ManagedAgentDeployRequest { Project = _root, AgentId = "wf-1", DeploymentName = "devwf" };
        if (identityRejected)
        {
            await Assert.ThrowsAsync<EndpointTrustException>(() => service.DeployAsync(request, default));
            Assert.DoesNotContain(store.Calls, call => call.StartsWith("upsert:", StringComparison.Ordinal));
            Assert.Null(config.List(_root).Single().LastDeployedBy);
            return;
        }
        await service.DeployAsync(request, default);

        Assert.Contains(store.Calls, call => call.StartsWith("upsert:", StringComparison.Ordinal));
        Assert.Equal("ServicePrincipal", config.List(_root).Single().LastDeployedBy?.ObjectType);
    }

    [Fact]
    public async Task ServicePrincipalWorkflowDeployPointsAtTheUserProfileCommandForItsDeployment()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var config = ManagedAgentFixtures.Store();
        var id = WorkflowFixtures.Write(_root, "Example");
        config.Add(_root, WorkflowFixtures.Record(workflowId: id.ToString()));
        var deployment = WorkflowFixtures.Deployment();
        ((IAgentDeploymentRegistry)config).Add(_root, deployment);
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail"));
        var service = new WorkflowDeployService(new WorkflowProjectResolver(ManagedAgentFixtures.AgentResolver(config),
            new AgentConfigLocator(), environments, new FakeWorkflowWorkspacePort()), config, config, new FakeWorkflowStorePort(),
            ManagedAgentFixtures.ActivationPass(connections), ManagedAgentFixtures.WorkflowStates(new FakeCopilotFileSystem()), principals, new FixedClock(ManagedAgentFixtures.Now));

        var result = await service.DeployAsync(new ManagedAgentDeployRequest { Project = _root, AgentId = "wf-1", DeploymentName = "devwf", Publish = true }, default);

        Assert.Contains($"1 connection reference is not bound: cr_mail. Run `msagent deployment connection update --project {Core.CommandLineArgument.Quote(_root)} --agent-id wf-1 --deployment-id {deployment.DeploymentId}` with a user profile to see and fix them.", result.Warnings);
    }

    [Fact]
    public async Task ServicePrincipalDraftWorkflowDeployPointsTheReferencesItLeftUnboundAtTheUserProfileCommand()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var config = ManagedAgentFixtures.Store();
        var id = WorkflowFixtures.Write(_root, "Example", activated: false);
        config.Add(_root, WorkflowFixtures.Record(workflowId: id.ToString()));
        var deployment = WorkflowFixtures.Deployment();
        ((IAgentDeploymentRegistry)config).Add(_root, deployment);
        var store = new FakeWorkflowStorePort();
        store.DeclaredConnectionReferences.Add("cr_teams");
        store.UnboundConnectionReferencesOnPush.AddRange(["cr_teams", "cr_mail"]);
        var service = new WorkflowDeployService(new WorkflowProjectResolver(ManagedAgentFixtures.AgentResolver(config),
            new AgentConfigLocator(), environments, new FakeWorkflowWorkspacePort()), config, config, store,
            ManagedAgentFixtures.ActivationPass(), ManagedAgentFixtures.WorkflowStates(new FakeCopilotFileSystem()), principals, new FixedClock(ManagedAgentFixtures.Now));

        var result = await service.DeployAsync(new ManagedAgentDeployRequest { Project = _root, AgentId = "wf-1", DeploymentName = "devwf" }, default);

        var command = $"msagent deployment connection update --project {Core.CommandLineArgument.Quote(_root)} --agent-id wf-1 --deployment-id {deployment.DeploymentId}";
        Assert.Contains($"Declared 1 connection reference(s) the environment did not have, so the workflow could land: cr_teams. Run `{command}` with a user profile to bind them.", result.Warnings);
        Assert.Contains($"1 connection reference(s) have no connection: cr_mail. Run `{command}` with a user profile to bind them.", result.Warnings);
    }

    [Fact]
    public async Task ServicePrincipalDeployOfAnAgentTheServiceRenamedPointsTheUserProfileCommandAtTheDeployedSchema()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        File.WriteAllText(Path.Combine(_root, AgentConfigLocator.ProjectSettingsFileName), "schemaName: con_agent\ndisplayName: Example\n");
        var config = ManagedAgentFixtures.Store();
        config.Add(_root, ManagedAgentFixtures.Agent());
        ((IAgentDeploymentRegistry)config).Add(_root, ManagedAgentFixtures.Deployment() with { DataverseUrl = CopilotTestFixtures.DataverseOrganization });
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = false };
        var attach = new RecordingAttachPort { SchemaNameReturns = "con_agent_renamed", OnAttach = () => workspaces.WorkspaceExists = true };
        var catalog = new FakeCopilotCatalogPort();
        var locator = CopilotTestFixtures.Locator(workspaces, new SystemCopilotFileSystem());
        var connections = new FakeConnectionPort();
        connections.Views.Add(ManagedAgentFixtures.Reference("cr_mail", "shared_mail"));
        var service = new ManagedAgentDeployService(ManagedAgentFixtures.AgentResolver(config), config, config,
            environments, locator, new CopilotWorkspaceService(workspaces, locator), ManagedAgentFixtures.Identities(),
            attach, catalog,
            new CopilotCatalogService(catalog, environments, locator, new FixedClock(ManagedAgentFixtures.Now), (_, _) => Task.CompletedTask),
            principals, new WorkflowActivationPass(connections, ManagedAgentFixtures.WorkflowStates(), principals), ManagedAgentFixtures.AgentNames(), new FixedClock(ManagedAgentFixtures.Now));

        var result = await service.DeployAsync(new ManagedAgentDeployRequest { Project = _root, AgentId = "agent-1", DeploymentName = "dev" }, default);

        Assert.Contains($"1 connection reference is not bound: cr_mail. Run `msagent deployment connection update --project {Core.CommandLineArgument.Quote(_root)} --agent-id agent-1 --deployment-id slot-1 --schema-name con_agent_renamed` with a user profile to see and fix them.", result.Warnings);
    }

    [Fact]
    public async Task ServicePrincipalWorkflowInitDoesNotRequireDataverseCoordinates()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal, dataverseCoordinates: false);
        var config = ManagedAgentFixtures.Store();
        WorkflowFixtures.Write(_root, "Example");
        var store = new FakeWorkflowStorePort();
        var service = new WorkflowInitService(config, new AgentConfigLocator(), environments,
            store, principals, new FakeWorkflowWorkspacePort());

        await service.InitAsync(
            new ManagedAgentInitRequest { McsWorkflowSource = _root, Name = "Example" }, default);

        Assert.Single(store.DeclarationWrites);
        Assert.Equal("ServicePrincipal", config.List(_root).Single().CreatedBy?.ObjectType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServicePrincipalDeploymentCreateUsesExistingCoordinates(bool profileCoordinates)
    {
        var (environments, principals, tokens) = await ContextAsync(AuthPrincipalType.ServicePrincipal, dataverseCoordinates: profileCoordinates);
        var config = ManagedAgentFixtures.Store();
        config.Add(_root, ManagedAgentFixtures.Agent());
        File.WriteAllText(Path.Combine(_root, AgentConfigLocator.ProjectSettingsFileName), "schemaName: con_agent\ndisplayName: Example\n");
        var service = new AgentDeploymentCreateService(ManagedAgentFixtures.AgentResolver(config), config,
            environments, ManagedAgentFixtures.Identities(), principals,
            CopilotTestFixtures.Locator(new FakeCopilotWorkspacePort { WorkspaceExists = true }, new SystemCopilotFileSystem()));

        await service.CreateAsync(new AgentDeploymentCreateRequest
        {
            Project = _root, AgentId = "agent-1", DeploymentName = "devtest", DeploymentType = DeploymentStages.Dev,
        }, default);

        Assert.Equal("ServicePrincipal", ((IAgentDeploymentRegistry)config).List(_root).Single().CreatedBy?.ObjectType);
        Assert.Single(tokens.Resources);
    }

    [Fact]
    public async Task WorkloadConsentFailsBeforeCatalogOrBrowserSideEffects()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.ServicePrincipal);
        var target = await environments.ResolveAsync("env-1", default);
        var connectors = new FakeConnectorCatalogPort();
        var browser = new RecordingBrowserLauncher();
        var flow = new BrowserConnectionConsentFlow(browser, new RecordingMessagePresenter(), connectors,
            principals, CoreServicesClusterCategory.Prod);

        await Assert.ThrowsAsync<UserPrincipalRequiredException>(() => flow.CreateConnectionAsync(target, "shared_office365", true, default));

        Assert.Empty(browser.Launched);
        Assert.Empty(connectors.ConnectionLookups);
    }

    [Fact]
    public async Task AgentPushCarriesTheCapturedContextToTheWorkspacePort()
    {
        var (environments, principals, _) = await ContextAsync(AuthPrincipalType.User);
        var captured = await environments.ResolveAsync("env-1", default);
        File.WriteAllText(Path.Combine(_root, AgentConfigLocator.ProjectSettingsFileName), "schemaName: con_agent\ndisplayName: Example\n");
        var config = ManagedAgentFixtures.Store();
        config.Add(_root, ManagedAgentFixtures.Agent());
        ((IAgentDeploymentRegistry)config).Add(_root, ManagedAgentFixtures.Deployment());
        var workspaces = new FakeCopilotWorkspacePort { WorkspaceExists = true };
        var catalog = new FakeCopilotCatalogPort();
        var locator = CopilotTestFixtures.Locator(workspaces, new SystemCopilotFileSystem());
        var service = new ManagedAgentDeployService(ManagedAgentFixtures.AgentResolver(config), config, config,
            environments, locator, new CopilotWorkspaceService(workspaces, locator), ManagedAgentFixtures.Identities(),
            new RecordingAttachPort(), catalog,
            new CopilotCatalogService(catalog, environments, locator, new FixedClock(ManagedAgentFixtures.Now)),
            principals, ManagedAgentFixtures.ActivationPass(), ManagedAgentFixtures.AgentNames(),
            new FixedClock(ManagedAgentFixtures.Now));

        await service.DeployAsync(new ManagedAgentDeployRequest { Project = _root, AgentId = "agent-1", DeploymentName = "dev" }, default);

        var pushed = Assert.Single(workspaces.PushedWorkspaces);
        Assert.NotNull(pushed.Context);
        Assert.Equal("captured-a", pushed.Context.Profile.ProfileId);
        Assert.Equal(captured.Context, pushed.Context);
    }
}

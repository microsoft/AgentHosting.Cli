using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

public sealed class ManagedAgentResolverTests
{
    [Theory]
    [InlineData(AgentTypes.McsAgent, "Source Agent", true)]
    [InlineData(AgentTypes.McsWorkflow, "Source Flow", true)]
    [InlineData(AgentTypes.McsAgent, "Gone Agent", false)]
    [InlineData(AgentTypes.McsWorkflow, "Gone Flow", false)]
    [InlineData(AgentTypes.McsAgent, "../outside", false)]
    [InlineData(AgentTypes.McsWorkflow, "../outside", false)]
    public void FindWorkspaceDirectory_FindsAnAgentOrWorkflowFolderAndNothingElse(string agentType, string agentLocation, bool found)
    {
        using var workspace = new TemporaryWorkspace(withProjectFile: false);
        var project = Path.Combine(workspace.Root, "project");
        workspace.AddFile(Path.Combine("project", "Source Agent", AgentConfigLocator.ProjectSettingsFileName), "displayName: \"Source Agent\"\nschemaName: \"con_source\"\n");
        workspace.AddFile(Path.Combine("outside", AgentConfigLocator.ProjectSettingsFileName), "displayName: \"Outside Agent\"\nschemaName: \"con_outside\"\n");
        WorkflowFixtures.Write(Path.Combine(project, "Source Flow"), "Source Flow");
        WorkflowFixtures.Write(Path.Combine(workspace.Root, "outside"), "Outside Flow");

        Assert.Equal(found ? Path.Combine(project, agentLocation) : null, ManagedAgentFixtures.AgentResolver(ManagedAgentFixtures.Store()).FindWorkspaceDirectory(project, ManagedAgentFixtures.Agent() with { AgentType = agentType, AgentLocation = agentLocation }));
    }
    [Theory]
    [InlineData("env-1")]
    [InlineData("")]
    public void TargetEnvironmentId_PrefersTheDeploymentsEnvironment(string recordEnvironmentId) =>
        Assert.Equal("env-2", ManagedAgentResolver.TargetEnvironmentId(ManagedAgentFixtures.Agent(environmentId: recordEnvironmentId), ManagedAgentFixtures.Deployment(environmentId: "env-2")));

    [Theory]
    [InlineData("env-1", "env-1", true)]
    [InlineData("env-1", "env-test", false)]
    [InlineData("env-test", "env-1", false)]
    [InlineData("env-test", "env-test", true)]
    [InlineData(null, "env-1", true)]
    [InlineData(null, "env-test", false)]
    [InlineData("", "env-1", true)]
    [InlineData("  ", "env-test", false)]
    [InlineData("ENV-1", "env-1", true)]
    [InlineData(null, "ENV-1", true)]
    public void WorkspaceStandsFor_FollowsTheConnectionOrTheHome(string? connectedEnvironmentId, string environmentId, bool standsFor)
    {
        var workspace = connectedEnvironmentId is null ? null : new CopilotWorkspaceInfo { WorkspacePath = "/work", AgentId = "agent-1", EnvironmentId = connectedEnvironmentId, DataverseOrganization = new Uri("https://contoso.crm.dynamics.com/") };

        Assert.Equal(standsFor, ManagedAgentResolver.WorkspaceStandsFor(workspace, ManagedAgentFixtures.Agent(), environmentId));
        Assert.Equal(string.IsNullOrWhiteSpace(connectedEnvironmentId) ? "env-1" : connectedEnvironmentId, ManagedAgentResolver.EnvironmentWorkspaceStandsFor(workspace, ManagedAgentFixtures.Agent()));
    }

    [Theory]
    [InlineData("env-1", true)]
    [InlineData("ENV-1", true)]
    [InlineData("env-test", false)]
    public void IsHomeEnvironment_ComparesWithTheRecordsEnvironmentIgnoringCase(string environmentId, bool home) =>
        Assert.Equal(home, ManagedAgentResolver.IsHomeEnvironment(ManagedAgentFixtures.Agent(), environmentId));

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", "")]
    public void TargetEnvironmentId_OfARecordWithNoEnvironment_NamesTheRecord(string recordEnvironmentId, string? deploymentEnvironmentId)
    {
        var deployment = deploymentEnvironmentId is null ? null : ManagedAgentFixtures.Deployment(environmentId: deploymentEnvironmentId);

        var failure = Assert.Throws<ManagedAgentException>(() => ManagedAgentResolver.TargetEnvironmentId(ManagedAgentFixtures.Agent(environmentId: recordEnvironmentId), deployment));

        Assert.Equal("agent-environment-missing", failure.ErrorKind);
        Assert.Equal(ExitCodes.Usage, failure.ExitCode);
        Assert.Contains("'Contoso Agent' (agent-1)", failure.Message, StringComparison.Ordinal);
    }
}

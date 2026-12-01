using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents.Storage;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Tests.ManagedAgents;

public sealed class McsDeploymentFieldsTests
{
    private static AgentDeploymentRecord Mcs() => new()
    {
        DeploymentId = "slot-1",
        AgentId = "agent-1",
        AgentType = AgentTypes.McsAgent,
        DeploymentType = DeploymentStages.Dev,
        DeploymentName = "dev",
        TenantId = "tenant-1",
        HomeEnvironmentId = "env-home",
        EnvironmentId = "env-1",
        EntityTag = "1",
    };

    [Fact]
    public void AnMcsDeploymentReadsItsEnvironment()
    {
        Assert.Equal("env-1", Mcs().McsEnvironmentId());
    }

    [Fact]
    public void AnMcsDeploymentReadsItsHomeEnvironment()
    {
        Assert.Equal("env-home", Mcs().McsHomeEnvironmentId());
    }

    [Fact]
    public void AMissingEnvironmentFailsLoudlyRatherThanSilently()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => (Mcs() with { EnvironmentId = null }).McsEnvironmentId());

        Assert.Contains("slot-1", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingHomeEnvironmentFailsLoudlyRatherThanSilently()
    {
        Assert.Throws<InvalidOperationException>(() => (Mcs() with { HomeEnvironmentId = null }).McsHomeEnvironmentId());
    }

    [Fact]
    public void ANullRecordIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => ((AgentDeploymentRecord)null!).McsEnvironmentId());
    }

    [Theory]
    [InlineData("https://contoso.crm.dynamics.com/", "https://contoso.crm.dynamics.com/")]
    [InlineData("https://Contoso.CRM.Dynamics.com", "https://contoso.crm.dynamics.com/")]
    [InlineData("https://contoso.crm.dynamics.com/api/data/v9.2/?select=name#top", "https://contoso.crm.dynamics.com/")]
    [InlineData("https://contoso.crm.dynamics.com:8443/main", "https://contoso.crm.dynamics.com:8443/")]
    public void WithTargetRecordsTheOrganizationRoot(string organization, string expected)
    {
        var deployment = Mcs().WithTarget(Target(organization));

        Assert.Equal(expected, deployment.DataverseUrl);
    }

    [Fact]
    public void WithTargetReplacesAStaleOrganization()
    {
        var deployment = (Mcs() with { DataverseUrl = "https://renamed.crm.dynamics.com/" }).WithTarget(Target("https://contoso.crm.dynamics.com/"));

        Assert.Equal("https://contoso.crm.dynamics.com/", deployment.DataverseUrl);
    }

    [Theory]
    [InlineData("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("aaaaaaaabbbbccccddddeeeeeeeeeeee", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("  not-a-guid  ", "not-a-guid")]
    public void WithTargetRecordsTheConfirmedIdsInCanonicalForm(string confirmed, string expected)
    {
        var deployment = Mcs().WithTarget(Target("https://contoso.crm.dynamics.com/"), confirmed, confirmed);

        Assert.Equal(expected, deployment.McsAgentId);
        Assert.Equal(expected, deployment.McsWorkflowId);
    }

    [Fact]
    public void WithTargetReplacesADifferentRecordedId()
    {
        var deployment = (Mcs() with { McsAgentId = "11111111-1111-1111-1111-111111111111", McsWorkflowId = "22222222-2222-2222-2222-222222222222" })
            .WithTarget(Target("https://contoso.crm.dynamics.com/"), "33333333-3333-3333-3333-333333333333", "44444444-4444-4444-4444-444444444444");

        Assert.Equal("33333333-3333-3333-3333-333333333333", deployment.McsAgentId);
        Assert.Equal("44444444-4444-4444-4444-444444444444", deployment.McsWorkflowId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void WithTargetKeepsTheRecordedIdsWhenTheTargetConfirmsNone(string? confirmed)
    {
        var recorded = Mcs() with { McsAgentId = "11111111-1111-1111-1111-111111111111", McsWorkflowId = "22222222-2222-2222-2222-222222222222" };

        var deployment = recorded.WithTarget(Target("https://contoso.crm.dynamics.com/"), confirmed, confirmed);

        Assert.Equal(recorded.McsAgentId, deployment.McsAgentId);
        Assert.Equal(recorded.McsWorkflowId, deployment.McsWorkflowId);
    }

    [Fact]
    public void WithTargetLeavesTheOtherFieldsAlone()
    {
        var recorded = Mcs() with { LastDeployedTime = DateTimeOffset.UnixEpoch };

        var deployment = recorded.WithTarget(Target("https://contoso.crm.dynamics.com/"), "33333333-3333-3333-3333-333333333333");

        Assert.Equal(recorded, deployment with { DataverseUrl = null, McsAgentId = null });
    }

    [Fact]
    public void WithTargetRejectsAMissingDeploymentOrTarget()
    {
        Assert.Throws<ArgumentNullException>(() => ((AgentDeploymentRecord)null!).WithTarget(Target("https://contoso.crm.dynamics.com/")));
        Assert.Throws<ArgumentNullException>(() => Mcs().WithTarget(null!));
    }

    private static CopilotEnvironmentContext Target(string organization) => ManagedAgentFixtures.EnvironmentContext() with { DataverseOrganization = new Uri(organization) };
}

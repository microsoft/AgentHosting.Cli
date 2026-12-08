using Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;
using Microsoft.Agents.Hosting.Cli.E2E.Scenarios;

namespace Microsoft.Agents.Hosting.Cli.Tests.E2EHarness;

public sealed class McsStepsTests : IDisposable
{
    private const string ConnectorId = "4f6d2a8c-3b1e-4c7a-9d5f-8e2b6c1a7d34";
    private const string EnvironmentId = "39b8de47-a594-e9f6-bb18-bac57b8ad289";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "msagent-mcs-steps-" + Guid.NewGuid().ToString("N"));

    public McsStepsTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task CreatingASlotRecordsTheCopysCustomConnectorsForItsEnvironmentOnlyOnceTheSlotExists(int exitCode, bool recorded)
    {
        var ledger = Ledger.Create(_directory, "test-run");
        var workspace = new Workspace { ScenarioId = "MA-22", Root = _directory, ProjectDirectory = _directory, AgentName = "ahe2e agent", SchemaName = "ahe2e_agent", ConnectorIds = [ConnectorId] };

        await McsSteps.CreateSlotAsync(Context(ledger, new FakeMsagent(Path.Combine(_directory, "msagent"), [("{}", exitCode)])), workspace, "e2e", EnvironmentId);

        Assert.Equal(recorded ? [(ResourceKind.McsFixtureConnector, ConnectorId, EnvironmentId, "ahe2e_agent", "MA-22")] : Array.Empty<(ResourceKind, string?, string?, string?, string)>(), ledger.Outstanding.Select(entry => (entry.Kind, entry.Cleanup.ConnectorId, entry.Cleanup.EnvironmentId, entry.Cleanup.SchemaName, entry.CreatedBy)));
    }

    private ScenarioContext Context(Ledger ledger, FakeMsagent fake)
    {
        var config = new E2EConfig();
        var transcript = new Transcript(_directory);
        var msagent = new MsagentCli(fake.ExecutablePath, transcript, Path.Combine(_directory, "dumps"));

        return new ScenarioContext
        {
            ScenarioId = "MA-22",
            Msagent = msagent,
            Config = config,
            Assert = new Assertions(transcript),
            Ledger = ledger,
            Workspaces = new Workspaces(_directory, Path.Combine(_directory, "ws"), config, "test"),
            Cloud = new CloudProbe(msagent, new AzureCli(transcript)),
            Session = new SessionResources(),
            Transcript = transcript,
            RunSuffix = "test",
            CancellationToken = CancellationToken.None,
        };
    }
}

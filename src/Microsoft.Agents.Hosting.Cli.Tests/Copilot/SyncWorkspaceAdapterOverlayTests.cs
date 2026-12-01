using Microsoft.Agents.Hosting.Cli.CopilotStudio;
using Microsoft.CopilotStudio.McsCore;

namespace Microsoft.Agents.Hosting.Cli.Tests.Copilot;

public sealed class SyncWorkspaceAdapterOverlayTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ah-overlay-" + Guid.NewGuid().ToString("N"));

    public SyncWorkspaceAdapterOverlayTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static SyncWorkspaceAdapter Create(OverlayFileAccessorFactory overlays)
    {
        var synchronizer = new RecordingWorkspaceSynchronizer();

        return new(
            synchronizer,
            synchronizer,
            new RecordingRetargetService(),
            new StubSolutionVersionsClient(),
            new StubComponentCollectionClient(),
            new StubOperationContextProvider(),
            new AgentHostDataverseHttpClientAccessor(new StubSyncAuthProvider()),
            new CopilotChangeMapper(),
            overlays);
    }

    private static DirectoryPath Root(string directory) => new(directory.Replace('\\', '/'));

    private static void Write(IFileAccessor accessor, string path, string content)
    {
        using var writer = new StreamWriter(accessor.OpenWrite(new AgentFilePath(path)));
        writer.Write(content);
    }

    private static string Read(IFileAccessor accessor, string path)
    {
        using var reader = new StreamReader(accessor.OpenRead(new AgentFilePath(path)));
        return reader.ReadToEnd();
    }

    [Fact]
    public void BeginOverlay_HoldsWritesMadeThroughSyncsFactory()
    {
        var overlays = new OverlayFileAccessorFactory();

        using (Create(overlays).BeginOverlay())
        {
            Write(overlays.Create(Root(_directory)), ".mcs/conn.json", "test");

            Assert.Equal("test", Read(overlays.Create(Root(_directory)), ".mcs/conn.json"));
            Assert.False(File.Exists(Path.Combine(_directory, ".mcs", "conn.json")));
        }

        Assert.False(overlays.Create(Root(_directory)).Exists(new AgentFilePath(".mcs/conn.json")));
        Assert.False(File.Exists(Path.Combine(_directory, ".mcs", "conn.json")));
    }

    [Fact]
    public void BeginOverlay_WriteThrough_TakesADirectoryAsMsagentNamesIt()
    {
        var overlays = new OverlayFileAccessorFactory();
        var collection = Path.Combine(_directory, "Shared Tools");
        Directory.CreateDirectory(collection);

        using (var overlay = Create(overlays).BeginOverlay())
        {
            overlay.WriteThrough(collection);
            Write(overlays.Create(Root(collection)), ".mcs/conn.json", "collection");
            Write(overlays.Create(Root(_directory)), ".mcs/conn.json", "agent");
        }

        Assert.Equal("collection", File.ReadAllText(Path.Combine(collection, ".mcs", "conn.json")));
        Assert.False(File.Exists(Path.Combine(_directory, ".mcs", "conn.json")));
    }

    [Fact]
    public void BeginOverlay_IsAtOrUnder_ComparesNamesAsTheDiskDoes()
    {
        var agent = Path.Combine(_directory, "Contoso Agent");
        var topics = Path.Combine(agent, "topics");
        Directory.CreateDirectory(topics);

        using var overlay = Create(new OverlayFileAccessorFactory()).BeginOverlay();

        Assert.True(overlay.IsAtOrUnder(agent, agent));
        Assert.True(overlay.IsAtOrUnder(topics, agent));
        Assert.False(overlay.IsAtOrUnder(agent, topics));
        Assert.False(overlay.IsAtOrUnder(Path.Combine(_directory, "Contoso Agent 2"), agent));
        Assert.Equal(Directory.Exists(Path.Combine(_directory, "contoso agent")), overlay.IsAtOrUnder(topics, Path.Combine(_directory, "contoso agent")));
    }
}

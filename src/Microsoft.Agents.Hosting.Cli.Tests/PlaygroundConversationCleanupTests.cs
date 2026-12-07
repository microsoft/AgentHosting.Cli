using System.Reflection;
using Microsoft.Agents.Hosting.Cli.Hosting;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class PlaygroundConversationCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SocketCleanupIsIdempotentEvenWhenEndpointCreationNeverSucceeded(bool createDirectory)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"msagent-handoff-test-{Guid.NewGuid():N}");
        var socketPath = Path.Combine(directory, "handoff.sock");
        if (createDirectory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(socketPath, []);
        }
        var channel = Assert.IsType<ConversationHandoffChannel>(Activator.CreateInstance(
            typeof(ConversationHandoffChannel),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [socketPath, null, null, directory, socketPath],
            culture: null));

        try
        {
            Assert.Null(Record.Exception(channel.Close));
            Assert.Null(Record.Exception(channel.Close));
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}

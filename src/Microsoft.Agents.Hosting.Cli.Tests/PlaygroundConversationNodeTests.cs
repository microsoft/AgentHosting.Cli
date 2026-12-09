using System.Diagnostics;
using System.Text;
using Microsoft.Agents.Hosting.Cli.Hosting;
using Xunit.Sdk;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class PlaygroundConversationNodeTests
{
    [Fact]
    public async Task PrivateHandoffEndsWithCleanEofForTheNativeNodeClient()
    {
        var node = FindNode();
        using var channel = ConversationHandoffChannel.Create();
        var payload = Encoding.UTF8.GetBytes("{\"version\":1}\n");
        var info = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("--eval");
        info.ArgumentList.Add("""
            const net = require('node:net');
            const locator = process.argv[1];
            const address = process.platform === 'win32' ? '\\\\.\\pipe\\' + locator : locator;
            const socket = net.createConnection(address);
            let ended = false;
            let bytes = 0;
            const timeout = setTimeout(() => { process.exitCode = 2; socket.destroy(); }, 5000);
            socket.on('data', data => { bytes += data.length; });
            socket.once('end', () => { ended = true; console.log('end:' + bytes); });
            socket.once('error', error => { process.exitCode = 1; console.error(error.code); });
            socket.once('close', () => { clearTimeout(timeout); if (!ended) process.exitCode = 1; });
            """);
        info.ArgumentList.Add(channel.Locator);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Node did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await channel.DeliverAsync(() => payload, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);

            Assert.True(process.ExitCode == 0, await stderr);
            Assert.Equal($"end:{payload.Length}", (await stdout).Trim());
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static string FindNode()
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(directory.Trim('"'), OperatingSystem.IsWindows() ? "node.exe" : "node");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw SkipException.ForSkip("Node.js was not found on PATH.");
    }
}

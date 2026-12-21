using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Playground;
using Microsoft.Agents.Hosting.Cli.Hosting;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class PlaygroundConversationTests
{
    [Fact]
    public async Task ProviderRequestsOneAmsTokenForTheExactSelectorsAndBoundUser()
    {
        AgentDeploymentAmsChannelTokenRequest? captured = null;
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var provider = new AmsPlaygroundConversationProvider((request, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            calls++;
            captured = request;
            return Task.FromResult(new DeploymentResult<DeploymentChannelToken>
            {
                Status = DeploymentOperationStatus.Created,
                Payload = Session(),
                TargetName = "Token",
            });
        }, () => DateTimeOffset.UtcNow);

        var connection = await provider.CreateAsync(new PlaygroundRequest
        {
            Target = "directline",
            AgentName = "code-agent",
            DeploymentName = "dev",
            EnvironmentId = "home-environment",
            SiteName = "web",
        }, cancellation.Token);

        Assert.Equal(1, calls);
        Assert.NotNull(captured);
        Assert.Equal("code-agent", captured.AgentName);
        Assert.Equal("dev", captured.DeploymentName);
        Assert.Equal("home-environment", captured.EnvironmentId);
        Assert.Equal("web", captured.SiteName);
        Assert.Equal("directline", captured.ChannelName);
        Assert.Matches("^dl_[A-Za-z0-9._-]{1,128}$", captured.UserId!);
        var conversation = Assert.IsType<PlaygroundConnection.Conversation>(connection);
        Assert.Equal(captured.UserId, conversation.UserId);
        Assert.Equal(Session(), conversation.Session);
        Assert.DoesNotContain("CANARY", connection.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("token")]
    [InlineData("conversation")]
    [InlineData("expiry")]
    public async Task ProviderRejectsIncompatibleAmsSessionsWithoutExposingThem(string invalid)
    {
        var session = invalid switch
        {
            "endpoint" => Session() with { Endpoint = "https://regional.example.test" },
            "token" => Session() with { Token = "CANARY invalid" },
            "conversation" => Session() with { ConversationId = "" },
            _ => Session() with { ExpiresInSeconds = 59 },
        };
        var provider = new AmsPlaygroundConversationProvider((_, _) =>
            Task.FromResult(new DeploymentResult<DeploymentChannelToken>
            {
                Status = DeploymentOperationStatus.Created,
                Payload = session,
                TargetName = "Token",
            }), () => DateTimeOffset.UtcNow);

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            provider.CreateAsync(new PlaygroundRequest(), CancellationToken.None));

        Assert.DoesNotContain("CANARY", failure.Message + failure.Remediation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LauncherWritesExactSingleUsePayloadWithoutProcessCredentialExposure()
    {
        var factory = new ConnectingFactory();
        var launcher = new PlaygroundLauncher(factory, TimeSpan.FromMilliseconds(10),
            new Dictionary<string, string>
            {
                ["DIRECTLINE_SESSION_PIPE"] = "stale-locator",
                ["M365_AGENTS_PLAYGROUND_DIRECTLINE_SESSION_PIPE"] = "stale-prefixed-locator",
            });
        var started = false;

        Assert.Equal(0, await launcher.RunAsync(Tool(), Connection(), () => started = true, CancellationToken.None));
        Assert.True(started);
        var json = await factory.Payload.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.EndsWith("\n", json, StringComparison.Ordinal);
        Assert.Equal(1, json.Count(character => character == '\n'));
        Assert.InRange(Encoding.UTF8.GetByteCount(json), 1, 8192);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(7, root.EnumerateObject().Count());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("conversationToken", root.GetProperty("kind").GetString());
        Assert.Equal(Session().Token, root.GetProperty("token").GetString());
        Assert.Equal(Session().ConversationId, root.GetProperty("conversationId").GetString());
        Assert.Equal("dl_test", root.GetProperty("userId").GetString());
        Assert.Equal(Session().Endpoint, root.GetProperty("endpoint").GetString());
        Assert.InRange(
            root.GetProperty("expiresInSeconds").GetInt32(),
            PlaygroundConversationHandoff.MinExpiresInSeconds,
            3600);
        Assert.NotNull(factory.Info);
        Assert.DoesNotContain("CANARY", string.Join(" ", factory.Info.ArgumentList), StringComparison.Ordinal);
        Assert.DoesNotContain(factory.Info.Environment.Values, value => value?.Contains("CANARY", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(factory.Info.Environment.Values, value => value?.Contains("stale-", StringComparison.Ordinal) == true);
        Assert.False(Directory.Exists(factory.Info.WorkingDirectory));
        Assert.False(File.Exists(factory.Locator));
    }

    [Fact]
    public async Task HandoffExpiryAccountsForTimeSpentIssuingAndDeliveringConversation()
    {
        var factory = new ConnectingFactory(TimeSpan.FromMilliseconds(1100));
        var provider = new AmsPlaygroundConversationProvider(async (_, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellationToken);
            return new DeploymentResult<DeploymentChannelToken>
            {
                Status = DeploymentOperationStatus.Created,
                Payload = Session(),
                TargetName = "Token",
            };
        }, () => DateTimeOffset.UtcNow);

        var connection = await provider.CreateAsync(new PlaygroundRequest(), CancellationToken.None);
        var launcher = new PlaygroundLauncher(factory);
        Assert.Equal(
            0,
            await launcher.RunAsync(
                Tool(),
                connection,
                () => { },
                CancellationToken.None));
        var json = await factory.Payload.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var document = JsonDocument.Parse(json);

        Assert.InRange(
            document.RootElement.GetProperty("expiresInSeconds").GetInt32(),
            PlaygroundConversationHandoff.MinExpiresInSeconds,
            3597);
    }

    [Fact]
    public async Task TerminalRoundtripPreservesConversationAndUserPrivately()
    {
        Task<int>? child = null;
        PlaygroundConnection? received = null;
        var expected = Connection();
        var terminal = new PlaygroundTerminalSession(
            pipe => child = PlaygroundTerminalSession.RunChildAsync(
                pipe, new CapturingLauncher(connection => received = connection), CancellationToken.None),
            TimeSpan.FromSeconds(10));

        Assert.Equal(0, await terminal.RunAsync(Tool(), expected, () => { }, CancellationToken.None));
        Assert.NotNull(child);
        Assert.Equal(0, await child.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(expected, Assert.IsType<PlaygroundConnection.Conversation>(received));
    }

    [Fact]
    public async Task TerminalStartupTimeoutStopsAnUnresponsiveChild()
    {
        var stops = 0;
        var terminal = new PlaygroundTerminalSession(
            _ => { },
            TimeSpan.FromMilliseconds(10),
            stopTerminal: () => stops++);

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            terminal.RunAsync(Tool(), Connection(), () => { }, CancellationToken.None));

        Assert.Equal(PlaygroundLaunchFailureKind.StartFailed, failure.Kind);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task HostedChildFailureIsReportedAsHandoffFailure()
    {
        Task? child = null;
        var terminal = new PlaygroundTerminalSession(
            pipe => child = RejectHostedHandoffAsync(pipe),
            TimeSpan.FromSeconds(5));

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            terminal.RunAsync(Tool(), Connection(), () => { }, CancellationToken.None));

        Assert.Contains("hosted conversation", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(child);
        await child.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static DeploymentChannelToken Session() => new()
    {
        Token = "CANARY-token",
        ConversationId = "CANARY-conversation",
        ExpiresInSeconds = 3600,
        SiteName = "default",
        Endpoint = "https://directline.botframework.com",
    };

    private static PlaygroundConnection.Conversation Connection() =>
        new(Session(), "dl_test", DateTimeOffset.UtcNow);

    private static PlaygroundTool Tool() => new(
        Path.Combine(AppContext.BaseDirectory, "node.exe"),
        [Path.Combine(AppContext.BaseDirectory, "cli.js")],
        Path.Combine(AppContext.BaseDirectory, "cli.js"),
        PlaygroundVersion.Parse("0.2.30"));

    private static async Task RejectHostedHandoffAsync(string pipeName)
    {
        await using var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(CancellationToken.None);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        Assert.NotNull(await reader.ReadLineAsync());
        await pipe.WriteAsync(new byte[] { 0 });
        await pipe.FlushAsync();
    }

    private sealed class CapturingLauncher(Action<PlaygroundConnection> capture) : IPlaygroundLauncher
    {
        public Task<int> RunAsync(PlaygroundTool tool, PlaygroundConnection connection, Action started, CancellationToken cancellationToken)
        {
            capture(connection);
            started();
            return Task.FromResult(0);
        }
    }

    private sealed class ConnectingFactory(TimeSpan? connectDelay = null) : IPlaygroundProcessFactory
    {
        public ProcessStartInfo? Info { get; private set; }
        public string? Locator { get; private set; }
        public TaskCompletionSource<string> Payload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IPlaygroundProcess Start(ProcessStartInfo startInfo)
        {
            Info = startInfo;
            var arguments = startInfo.ArgumentList.ToList();
            var index = arguments.IndexOf("--directline-session-pipe");
            Assert.True(index >= 0);
            Locator = arguments[index + 1];
            var read = ReadAsync(Locator);
            return new ReadingProcess(read);
        }

        private async Task ReadAsync(string locator)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                if (connectDelay is { } delay && delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, timeout.Token);
                }

                string payload;
                if (OperatingSystem.IsWindows())
                {
                    await using var pipe = new NamedPipeClientStream(".", locator, PipeDirection.In, PipeOptions.Asynchronous);
                    await pipe.ConnectAsync(timeout.Token);
                    using var reader = new StreamReader(pipe);
                    payload = await reader.ReadToEndAsync(timeout.Token);
                }
                else
                {
                    Assert.True(Path.IsPathFullyQualified(locator));
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(locator));
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                        File.GetUnixFileMode(Path.GetDirectoryName(locator)!));
                    using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(locator), timeout.Token);
                    await using var stream = new NetworkStream(socket);
                    using var reader = new StreamReader(stream);
                    payload = await reader.ReadToEndAsync(timeout.Token);
                }
                Payload.SetResult(payload);
            }
            catch (Exception failure)
            {
                Payload.TrySetException(failure);
                throw;
            }
        }
    }

    private sealed class ReadingProcess(Task read) : IPlaygroundProcess
    {
        public int Id => 12345;
        public bool HasExited => read.IsCompleted;
        public int ExitCode => 0;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => read.WaitAsync(cancellationToken);
        public void SendInterrupt() { }
        public void KillTree() { }
        public void Dispose() { }
    }
}

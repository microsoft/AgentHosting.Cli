using System.Diagnostics;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Playground;
using Microsoft.Agents.Hosting.Cli.Hosting;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class PlaygroundConversationLifecycleTests
{
    [Theory]
    [InlineData("unicode-size")]
    [InlineData("token-control")]
    [InlineData("conversation-length")]
    [InlineData("user")]
    [InlineData("endpoint-query")]
    [InlineData("endpoint-path")]
    [InlineData("expiry")]
    public async Task InvalidHandoffFailsBeforeStartingProcessWithoutExposingSession(string invalid)
    {
        var factory = new LifecycleFactory();
        var session = Session();
        session = invalid switch
        {
            "unicode-size" => session with { Token = new string('\u4e00', 4096) },
            "token-control" => session with { Token = "CANARY\u0001" },
            "conversation-length" => session with { ConversationId = new string('a', 257) },
            "endpoint-query" => session with { Endpoint = "https://directline.botframework.com?value=CANARY" },
            "endpoint-path" => session with { Endpoint = "https://directline.botframework.com/v3/directline" },
            "expiry" => session with { ExpiresInSeconds = 86401 },
            _ => session,
        };
        var connection = new PlaygroundConnection.Conversation(
            session,
            invalid == "user" ? "dl_invalid user" : "dl_test",
            DateTimeOffset.UtcNow);

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            new PlaygroundLauncher(factory).RunAsync(Tool(), connection, () => { }, CancellationToken.None));

        Assert.Equal(PlaygroundLaunchFailureKind.InvalidTarget, failure.Kind);
        Assert.DoesNotContain("CANARY", failure.Message + failure.Remediation, StringComparison.Ordinal);
        Assert.Equal(0, factory.Starts);
    }

    [Fact]
    public async Task ProcessStartFailureRemovesAllOwnedHandoffArtifacts()
    {
        var factory = new LifecycleFactory { FailStart = true };
        var acknowledged = false;

        await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            new PlaygroundLauncher(factory).RunAsync(
                Tool(), new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
                () => acknowledged = true, CancellationToken.None));

        Assert.Equal(1, factory.Starts);
        Assert.False(acknowledged);
        AssertCleaned(factory);
    }

    [Fact]
    public async Task CancellationWhileWaitingForPlaygroundStopsOnlyOwnedProcessAndRemovesEndpoint()
    {
        using var cancellation = new CancellationTokenSource();
        var factory = new LifecycleFactory();
        var acknowledged = false;
        var launch = new PlaygroundLauncher(factory, TimeSpan.FromMilliseconds(1)).RunAsync(
            Tool(), new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
            () => acknowledged = true, cancellation.Token);

        try
        {
            await factory.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cancellation.Cancel();
        }

        var failure = await Record.ExceptionAsync(() => launch.WaitAsync(TimeSpan.FromSeconds(10)));

        if (failure is null)
        {
            Assert.Equal(130, await launch);
        }
        else
        {
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
        }
        Assert.False(acknowledged);
        Assert.True(factory.Process.Stopped);
        AssertCleaned(factory);
    }

    [Fact]
    public async Task EarlyProcessExitDoesNotAcknowledgeAHandoffThatNeverHappened()
    {
        var factory = new LifecycleFactory { ExitImmediately = true };
        var acknowledged = false;

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            new PlaygroundLauncher(factory).RunAsync(
                Tool(), new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
                () => acknowledged = true, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(PlaygroundLaunchFailureKind.StartFailed, failure.Kind);
        Assert.Equal(1, factory.Starts);
        Assert.False(acknowledged);
        AssertCleaned(factory);
    }

    [Fact]
    public async Task ProcessErrorDuringDeliveryIsNotAcknowledgedAsStartup()
    {
        var factory = new LifecycleFactory();
        factory.Process.ExitCode = 7;
        var launcher = new PlaygroundLauncher(
            factory,
            TimeSpan.FromMilliseconds(1),
            deleteDirectory: null,
            delay: null,
            inheritedEnvironment: null,
            conversationHandoffTimeout: TimeSpan.FromSeconds(5),
            conversationDelivery: (_, _, _) =>
            {
                factory.Process.Exit();
                return Task.CompletedTask;
            });
        Task<int>? childTask = null;
        var terminal = new PlaygroundTerminalSession(
            pipe => childTask = PlaygroundTerminalSession.RunChildAsync(pipe, launcher, CancellationToken.None),
            TimeSpan.FromSeconds(10));
        var acknowledged = false;

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() => terminal.RunAsync(
            Tool(), new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
            () => acknowledged = true, CancellationToken.None));

        Assert.Equal(PlaygroundLaunchFailureKind.StartFailed, failure.Kind);
        Assert.False(acknowledged);
        Assert.NotNull(childTask);
        Assert.Equal(1, await childTask.WaitAsync(TimeSpan.FromSeconds(5)));
        AssertCleaned(factory);
    }

    [Fact]
    public async Task HandoffTimeoutIsReportedSeparatelyFromDeliveryFailure()
    {
        var factory = new LifecycleFactory();
        var launcher = new PlaygroundLauncher(
            factory,
            TimeSpan.FromMilliseconds(1),
            deleteDirectory: null,
            delay: null,
            inheritedEnvironment: null,
            conversationHandoffTimeout: TimeSpan.FromMilliseconds(10));

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            launcher.RunAsync(
                Tool(),
                new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
                () => { },
                CancellationToken.None));

        Assert.Contains("startup deadline", failure.Message, StringComparison.Ordinal);
        Assert.Null(failure.InnerException);
        Assert.True(factory.Process.Stopped);
        AssertCleaned(factory);
    }

    [Fact]
    public async Task HandoffDeliveryFaultIsReportedWithoutLeakingItsDetails()
    {
        var factory = new LifecycleFactory();
        var launcher = new PlaygroundLauncher(
            factory,
            TimeSpan.FromMilliseconds(1),
            deleteDirectory: null,
            delay: null,
            inheritedEnvironment: null,
            conversationHandoffTimeout: TimeSpan.FromSeconds(1),
            conversationDelivery: (_, _, _) => Task.FromException(new IOException("CANARY-delivery-fault")));

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            launcher.RunAsync(
                Tool(),
                new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
                () => { },
                CancellationToken.None));

        Assert.Contains("handoff failed", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.DoesNotContain("CANARY", failure.Message + failure.Remediation, StringComparison.Ordinal);
        Assert.True(factory.Process.Stopped);
        AssertCleaned(factory);
    }

    [Fact]
    public async Task HandoffDeliveryFaultAtDeadlineIsNotReportedAsTimeout()
    {
        var factory = new LifecycleFactory();
        var launcher = new PlaygroundLauncher(
            factory,
            TimeSpan.FromMilliseconds(1),
            deleteDirectory: null,
            delay: null,
            inheritedEnvironment: null,
            conversationHandoffTimeout: TimeSpan.FromMilliseconds(20),
            conversationDelivery: async (_, _, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw new IOException("CANARY-delivery-fault");
                }
            });

        var failure = await Assert.ThrowsAsync<PlaygroundLaunchException>(() =>
            launcher.RunAsync(
                Tool(),
                new PlaygroundConnection.Conversation(Session(), "dl_test", DateTimeOffset.UtcNow),
                () => { },
                CancellationToken.None));

        Assert.Contains("handoff failed", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.DoesNotContain("CANARY", failure.Message + failure.Remediation, StringComparison.Ordinal);
    }

    private static void AssertCleaned(LifecycleFactory factory)
    {
        Assert.NotNull(factory.Info);
        Assert.False(Directory.Exists(factory.Info.WorkingDirectory));
        var arguments = factory.Info.ArgumentList.ToList();
        var index = arguments.IndexOf("--directline-session-pipe");
        Assert.True(index >= 0);
        var locator = arguments[index + 1];
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(File.Exists(locator));
            Assert.False(Directory.Exists(Path.GetDirectoryName(locator)));
        }
    }

    private static DeploymentChannelToken Session() => new()
    {
        Token = "CANARY-token",
        ConversationId = "CANARY-conversation",
        Endpoint = "https://directline.botframework.com",
        ExpiresInSeconds = 3600,
        SiteName = "default",
    };

    private static PlaygroundTool Tool() => new(
        Path.Combine(AppContext.BaseDirectory, "node.exe"),
        [Path.Combine(AppContext.BaseDirectory, "cli.js")],
        Path.Combine(AppContext.BaseDirectory, "cli.js"),
        PlaygroundVersion.Parse("0.2.30"));

    private sealed class LifecycleFactory : IPlaygroundProcessFactory
    {
        public bool FailStart { get; init; }
        public bool ExitImmediately { get; init; }
        public int Starts { get; private set; }
        public ProcessStartInfo? Info { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public OwnedProcess Process { get; } = new();

        public IPlaygroundProcess Start(ProcessStartInfo startInfo)
        {
            Starts++;
            Info = startInfo;
            Started.SetResult();
            if (FailStart)
            {
                throw new IOException("CANARY");
            }
            if (ExitImmediately)
            {
                Process.Exit();
            }
            return Process;
        }
    }

    private sealed class OwnedProcess : IPlaygroundProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stopped { get; private set; }
        public int Id => 12345;
        public bool HasExited => _exited.Task.IsCompleted;
        public int ExitCode { get; set; }
        public void Exit() => _exited.TrySetResult();
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exited.Task.WaitAsync(cancellationToken);
        public void SendInterrupt() { Stopped = true; Exit(); }
        public void KillTree() { Stopped = true; Exit(); }
        public void Dispose() { }
    }
}

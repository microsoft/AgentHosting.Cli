using System.Net.Sockets;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Agents.Hosting.Cli.Core.Playground;

namespace Microsoft.Agents.Hosting.Cli.Hosting;

/// <summary>A private, single-client endpoint that delivers one conversation handoff to the playground child.</summary>
internal sealed class ConversationHandoffChannel : IDisposable
{
    private const int MaxUnixSocketPathLength = 100;
    private const string SocketFileName = "handoff.sock";

    private readonly NamedPipeServerStream? _pipe;
    private readonly Socket? _listener;
    private readonly string? _directory;

    private ConversationHandoffChannel(
        string locator,
        NamedPipeServerStream? pipe,
        Socket? listener,
        string? directory)
    {
        Locator = locator;
        _pipe = pipe;
        _listener = listener;
        _directory = directory;
    }

    public string Locator { get; }

    public static ConversationHandoffChannel Create() =>
        OperatingSystem.IsWindows() ? CreatePipe() : CreateUnixSocket();

    public async Task DeliverAsync(Func<byte[]> createPayload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createPayload);

        if (OperatingSystem.IsWindows())
        {
            await DeliverPipeAsync(_pipe!, createPayload, cancellationToken).ConfigureAwait(false);
            return;
        }

        await DeliverSocketAsync(_listener!, createPayload, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => Close();

    public void Close()
    {
        _pipe?.Dispose();
        if (_directory is null)
        {
            _listener?.Dispose();
            return;
        }

        var cleanupFailure = TryCleanupUnixEndpoint(_listener, _directory);
        if (cleanupFailure is not null)
        {
            throw new PlaygroundLaunchException(
                PlaygroundLaunchFailureKind.CleanupFailed,
                "The playground conversation handoff endpoint could not be removed.",
                "Close the playground process and remove the owned handoff endpoint before retrying.",
                cleanupFailure);
        }
    }

    private static ConversationHandoffChannel CreatePipe()
    {
        var name = $"msagent-directline-{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(
            name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        return new ConversationHandoffChannel(name, pipe, null, null);
    }

    [UnsupportedOSPlatform("windows")]
    private static ConversationHandoffChannel CreateUnixSocket()
    {
        var name = $"msagent-handoff-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), name);
        if (!IsUnixSocketPathWithinLimit(Path.Combine(directory, SocketFileName)))
        {
            directory = Path.Combine("/tmp", name);
        }

        var socketPath = Path.Combine(directory, SocketFileName);
        if (!IsUnixSocketPathWithinLimit(socketPath))
        {
            throw StartFailure(null);
        }

        Socket? listener = null;
        try
        {
            Directory.CreateDirectory(directory);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(1);
            return new ConversationHandoffChannel(socketPath, null, listener, directory);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or SocketException or ArgumentException)
        {
            var cleanupFailure = TryCleanupUnixEndpoint(listener, directory);
            throw StartFailure(cleanupFailure is null
                ? failure
                : new AggregateException(failure, cleanupFailure));
        }
    }

    private static Exception? TryCleanupUnixEndpoint(Socket? listener, string directory)
    {
        List<Exception>? failures = null;
        try
        {
            listener?.Dispose();
        }
        catch (Exception failure)
        {
            failures = [failure];
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception failure)
        {
            failures ??= [];
            failures.Add(failure);
        }

        return failures switch
        {
            null => null,
            { Count: 1 } => failures[0],
            _ => new AggregateException(failures),
        };
    }

    internal static bool IsUnixSocketPathWithinLimit(string path) =>
        Encoding.UTF8.GetByteCount(path) <= MaxUnixSocketPathLength;

    [SupportedOSPlatform("windows")]
    private static async Task DeliverPipeAsync(
        NamedPipeServerStream pipe,
        Func<byte[]> createPayload,
        CancellationToken cancellationToken)
    {
        await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        var payload = createPayload();
        await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        await Task.Run(pipe.WaitForPipeDrain, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        pipe.Dispose();
    }

    private static async Task DeliverSocketAsync(
        Socket listener,
        Func<byte[]> createPayload,
        CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
        var payload = createPayload();
        var sent = 0;
        while (sent < payload.Length)
        {
            sent += await client.SendAsync(payload.AsMemory(sent), SocketFlags.None, cancellationToken).ConfigureAwait(false);
        }

        client.Shutdown(SocketShutdown.Send);
    }

    private static PlaygroundLaunchException StartFailure(Exception? innerException) => new(
        PlaygroundLaunchFailureKind.StartFailed,
        "The playground conversation handoff endpoint could not be created.",
        "Verify the local profile is writable and try again.",
        innerException);
}

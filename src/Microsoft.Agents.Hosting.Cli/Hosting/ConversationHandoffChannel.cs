using System.Net.Sockets;
using System.IO.Pipes;
using System.Runtime.Versioning;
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
    private readonly string? _socketPath;

    private ConversationHandoffChannel(
        string locator,
        NamedPipeServerStream? pipe,
        Socket? listener,
        string? directory,
        string? socketPath)
    {
        Locator = locator;
        _pipe = pipe;
        _listener = listener;
        _directory = directory;
        _socketPath = socketPath;
    }

    public string Locator { get; }

    public static ConversationHandoffChannel Create() =>
        OperatingSystem.IsWindows() ? CreatePipe() : CreateUnixSocket();

    public async Task DeliverAsync(byte[] payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (OperatingSystem.IsWindows())
        {
            await DeliverPipeAsync(_pipe!, payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        await DeliverSocketAsync(_listener!, payload, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => Close();

    public void Close()
    {
        _pipe?.Dispose();
        _listener?.Dispose();
        try
        {
            if (_directory is not null)
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }
            }
            else if (_socketPath is not null)
            {
                File.Delete(_socketPath);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw new PlaygroundLaunchException(
                PlaygroundLaunchFailureKind.CleanupFailed,
                "The playground conversation handoff endpoint could not be removed.",
                "Close the playground process and remove the owned handoff endpoint before retrying.",
                failure);
        }
    }

    private static ConversationHandoffChannel CreatePipe()
    {
        var name = $"msagent-directline-{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(
            name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        return new ConversationHandoffChannel(name, pipe, null, null, null);
    }

    [UnsupportedOSPlatform("windows")]
    private static ConversationHandoffChannel CreateUnixSocket()
    {
        var name = $"msagent-handoff-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), name);
        if (Path.Combine(directory, SocketFileName).Length > MaxUnixSocketPathLength)
        {
            directory = Path.Combine("/tmp", name);
        }

        var socketPath = Path.Combine(directory, SocketFileName);
        if (socketPath.Length > MaxUnixSocketPathLength)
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
            return new ConversationHandoffChannel(socketPath, null, listener, directory, socketPath);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or SocketException or ArgumentException)
        {
            new ConversationHandoffChannel(socketPath, null, listener, directory, socketPath).Close();
            throw StartFailure(failure);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task DeliverPipeAsync(NamedPipeServerStream pipe, byte[] payload, CancellationToken cancellationToken)
    {
        await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        await Task.Run(pipe.WaitForPipeDrain, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        pipe.Dispose();
    }

    private static async Task DeliverSocketAsync(Socket listener, byte[] payload, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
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

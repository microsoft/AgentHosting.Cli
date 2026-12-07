using System.Diagnostics;
using Microsoft.Agents.Hosting.Cli.Core.Errors;

namespace Microsoft.Agents.Hosting.Cli.Core.Playground;

/// <summary>Safe, privacy-preserving categories for foreground playground launch failures.</summary>
public enum PlaygroundLaunchFailureKind
{
    InvalidTool,
    InvalidTarget,
    InvalidClientId,
    InvalidTenantId,
    InvalidLaunchDirectory,
    StartFailed,
    CleanupFailed,
}

/// <summary>
/// A bounded playground launch failure whose message and remediation never carry process or secret details.
/// An optional local OS failure may be retained as <see cref="Exception.InnerException"/> for diagnostics
/// only; it is never rendered to the user.
/// </summary>
public sealed class PlaygroundLaunchException(
    PlaygroundLaunchFailureKind kind,
    string message,
    string remediation,
    Exception? innerException = null) : Exception(message, innerException)
{
    public PlaygroundLaunchFailureKind Kind { get; } = kind;

    /// <summary>The registered CLI error identifier for the launch failure.</summary>
    public int ErrorCode => Kind switch
    {
        PlaygroundLaunchFailureKind.InvalidTool
            or PlaygroundLaunchFailureKind.InvalidTarget
            or PlaygroundLaunchFailureKind.InvalidClientId
            or PlaygroundLaunchFailureKind.InvalidTenantId
            or PlaygroundLaunchFailureKind.InvalidLaunchDirectory => ErrorCodes.Playground.InvalidLaunchConfiguration,
        PlaygroundLaunchFailureKind.StartFailed => ErrorCodes.Playground.StartFailed,
        PlaygroundLaunchFailureKind.CleanupFailed => ErrorCodes.Playground.CleanupFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };

    public string Remediation { get; } = remediation;
}

/// <summary>The fully materialized argument and child-environment contract for one launch.</summary>
public sealed record PlaygroundLaunchPlan(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment)
{
    public string? WorkingDirectory { get; init; }
}

/// <summary>Launches a playground session and reports successful process startup.</summary>
public interface IPlaygroundLauncher
{
    Task<int> RunAsync(
        PlaygroundTool tool,
        PlaygroundConnection connection,
        Action started,
        CancellationToken cancellationToken);
}

/// <summary>Non-secret, transport-specific inputs for a native playground launch.</summary>
public abstract record PlaygroundConnection
{
    private PlaygroundConnection() { }

    public sealed record DirectLine : PlaygroundConnection;

    public sealed record DirectEngine(
        Operations.LiveTestDestination Target,
        Guid ClientId) : PlaygroundConnection;

    /// <summary>A hosted Direct Line conversation token bound to one user; its credential is never printed.</summary>
    public sealed record Conversation(
        Operations.DeploymentChannelToken Session,
        string UserId,
        DateTimeOffset IssuedAtUtc) : PlaygroundConnection
    {
        public override string ToString() => "Conversation { Session = <redacted>, UserId = <redacted> }";
    }
}

/// <summary>The small process lifecycle seam used to test ownership and shutdown ordering.</summary>
public interface IPlaygroundProcessFactory
{
    IPlaygroundProcess Start(ProcessStartInfo startInfo);
}

/// <summary>One exact child process owned by a foreground playground invocation.</summary>
public interface IPlaygroundProcess : IDisposable
{
    int Id { get; }

    bool HasExited { get; }

    int ExitCode { get; }

    Task WaitForExitAsync(CancellationToken cancellationToken);

    void SendInterrupt();

    void KillTree();
}

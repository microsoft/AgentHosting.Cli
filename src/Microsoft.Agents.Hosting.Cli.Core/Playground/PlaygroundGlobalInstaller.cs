using Microsoft.Agents.Hosting.Cli.Core.Errors;

namespace Microsoft.Agents.Hosting.Cli.Core.Playground;

/// <summary>Installs the global playground package using the user's detected npm.</summary>
public interface IPlaygroundGlobalInstaller
{
    Task<PlaygroundTool> InstallAsync(CancellationToken cancellationToken, PlaygroundVersion? minimumVersion = null);
}

/// <summary>Safe, fixed categories for a global playground installation failure.</summary>
public enum PlaygroundInstallFailureKind
{
    Prerequisite,
    NodeNotFound,
    NodeInvalidVersion,
    NodeBelowMinimum,
    NodeProbeTimedOut,
    NodeProbeFailed,
    NpmInvalidVersion,
    NpmProbeTimedOut,
    NpmProbeFailed,
    Permission,
    Network,
    NpmNotFound,
    Timeout,
    GenericInstall,
    PostVerification,
}

/// <summary>A sanitized failure produced while installing or verifying the playground.</summary>
public sealed class PlaygroundInstallException : Exception
{
    public PlaygroundInstallException(
        PlaygroundInstallFailureKind kind,
        string message,
        string remediation,
        int? exitCode = null)
        : base(message)
    {
        Kind = kind;
        Remediation = remediation;
        ExitCode = exitCode;
    }

    public PlaygroundInstallFailureKind Kind { get; }

    public int? ExitCode { get; }

    /// <summary>The registered CLI error identifier, separate from the npm process exit code.</summary>
    public int ErrorCode => Kind switch
    {
        PlaygroundInstallFailureKind.Prerequisite => ErrorCodes.Playground.PrerequisiteUnavailable,
        PlaygroundInstallFailureKind.NodeNotFound => ErrorCodes.Playground.NodeNotFound,
        PlaygroundInstallFailureKind.NodeInvalidVersion => ErrorCodes.Playground.NodeInvalidVersion,
        PlaygroundInstallFailureKind.NodeBelowMinimum => ErrorCodes.Playground.NodeBelowMinimum,
        PlaygroundInstallFailureKind.NodeProbeTimedOut => ErrorCodes.Playground.NodeProbeTimedOut,
        PlaygroundInstallFailureKind.NodeProbeFailed => ErrorCodes.Playground.NodeProbeFailed,
        PlaygroundInstallFailureKind.NpmNotFound => ErrorCodes.Playground.NpmNotFound,
        PlaygroundInstallFailureKind.NpmInvalidVersion => ErrorCodes.Playground.NpmInvalidVersion,
        PlaygroundInstallFailureKind.NpmProbeTimedOut => ErrorCodes.Playground.NpmProbeTimedOut,
        PlaygroundInstallFailureKind.NpmProbeFailed => ErrorCodes.Playground.NpmProbeFailed,
        PlaygroundInstallFailureKind.Permission => ErrorCodes.Playground.InstallPermissionDenied,
        PlaygroundInstallFailureKind.Network => ErrorCodes.Playground.InstallNetworkFailed,
        PlaygroundInstallFailureKind.Timeout => ErrorCodes.Playground.InstallTimedOut,
        PlaygroundInstallFailureKind.GenericInstall => ErrorCodes.Playground.InstallFailed,
        PlaygroundInstallFailureKind.PostVerification => ErrorCodes.Playground.PostVerificationFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };

    public string Remediation { get; }
}

/// <summary>Installs the playground globally through the user's native npm configuration.</summary>
public sealed class PlaygroundGlobalInstaller : IPlaygroundGlobalInstaller
{
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromSeconds(600);

    private const string PackageSpecifier = "@microsoft/m365agentsplayground@latest";

    private readonly IPlaygroundToolLocator _toolLocator;
    private readonly IPlaygroundProcessRunner _processRunner;

    public PlaygroundGlobalInstaller(
        IPlaygroundToolLocator toolLocator,
        IPlaygroundProcessRunner processRunner)
    {
        _toolLocator = toolLocator;
        _processRunner = processRunner;
    }

    public async Task<PlaygroundTool> InstallAsync(CancellationToken cancellationToken, PlaygroundVersion? minimumVersion = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var npmDiscovery = await DetectNpmAsync(cancellationToken).ConfigureAwait(false);
        if (npmDiscovery.Tool is not { } npm)
        {
            throw CreatePrerequisiteFailure(npmDiscovery);
        }

        var request = new PlaygroundProcessRequest
        {
            ExecutablePath = npm.ExecutablePath,
            Arguments = [.. npm.ArgumentPrefix, "install", "-g", PackageSpecifier],
            Timeout = InstallTimeout,
        };

        PlaygroundProcessResult result;
        try
        {
            result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            throw CreateFailure(
                PlaygroundInstallFailureKind.Timeout,
                "npm did not finish installing the playground within the allowed time.",
                "Check registry connectivity and try the installation again.");
        }
        catch (FileNotFoundException)
        {
            throw CreateFailure(
                PlaygroundInstallFailureKind.NpmNotFound,
                "The npm executable could not be found while installing the playground package.",
                "Ensure npm is installed and available on PATH, then try again.");
        }
        catch (Exception)
        {
            throw CreateFailure(
                PlaygroundInstallFailureKind.GenericInstall,
                "npm could not install the playground package.",
                "Review your npm installation and configuration, then try again.");
        }

        if (result.ExitCode != 0)
        {
            throw CreateInstallFailure(result);
        }

        cancellationToken.ThrowIfCancellationRequested();

        PlaygroundToolDiscoveryResult verification;
        try
        {
            verification = await _toolLocator.LocateAsync(cancellationToken, minimumVersion).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            throw CreateVerificationTimeout();
        }
        catch (Exception)
        {
            throw CreatePostVerificationFailure();
        }

        if (verification.Tool is not { } installedTool ||
            installedTool.Version < (minimumVersion ?? PlaygroundToolLocator.MinimumPlaygroundVersion))
        {
            throw verification.Tool is null && verification.Rejections.Any(
                    rejection => rejection.Failure.Kind == PlaygroundFailureKind.ProbeTimedOut)
                ? CreateVerificationTimeout()
                : CreatePostVerificationFailure();
        }

        PlaygroundToolDiscoveryResult nodeVerification;
        try
        {
            nodeVerification = await _toolLocator.DetectNodeAsync(installedTool, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            throw CreateNodeVerificationTimeout();
        }
        catch (Exception)
        {
            throw CreatePostVerificationFailure();
        }

        if (nodeVerification.Tool is null)
        {
            throw nodeVerification.Rejections.Any(
                    rejection => rejection.Failure.Kind == PlaygroundFailureKind.NodeProbeTimedOut)
                ? CreateNodeVerificationTimeout()
                : CreatePrerequisiteFailure(nodeVerification);
        }

        return installedTool;
    }

    private async Task<PlaygroundToolDiscoveryResult> DetectNpmAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            return await _toolLocator.DetectNpmAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw CreateFailure(
                PlaygroundInstallFailureKind.Prerequisite,
                "A supported Node.js and npm installation could not be detected.",
                PlaygroundToolLocator.NodeInstallRemediation);
        }
    }

    private static PlaygroundInstallException CreateVerificationTimeout() => CreateFailure(
        PlaygroundInstallFailureKind.Timeout,
        "The playground installation verification did not complete within the allowed time.",
        "Restart the terminal and ensure npm's global bin directory is on PATH, then try again.");

    private static PlaygroundInstallException CreateNodeVerificationTimeout() => CreateFailure(
        PlaygroundInstallFailureKind.Timeout,
        "The installed playground's Node.js runtime check timed out.",
        PlaygroundToolLocator.NodeInstallRemediation);

    private static PlaygroundInstallException CreatePrerequisiteFailure(
        PlaygroundToolDiscoveryResult discovery)
    {
        var failure = discovery.Rejections
            .Select(rejection => rejection.Failure)
            .LastOrDefault(rejection => rejection.Kind != PlaygroundFailureKind.InvalidPathEntry);

        return failure?.Kind switch
        {
            PlaygroundFailureKind.NodeNotFound => CreateFailure(
                PlaygroundInstallFailureKind.NodeNotFound,
                "Node.js 22.17.1 or newer was not found on PATH.",
                PlaygroundToolLocator.NodeInstallRemediation,
                failure.ExitCode),
            PlaygroundFailureKind.NodeInvalidVersion => CreateFailure(
                PlaygroundInstallFailureKind.NodeInvalidVersion,
                "Node.js returned an invalid version.",
                PlaygroundToolLocator.NodeInstallRemediation,
                failure.ExitCode),
            PlaygroundFailureKind.NodeBelowMinimum => CreateFailure(
                PlaygroundInstallFailureKind.NodeBelowMinimum,
                failure.ObservedVersion is { } observedVersion
                    ? $"Node.js version {observedVersion} is below the required minimum {PlaygroundToolLocator.MinimumNodeVersion}."
                    : $"Node.js is below the required version {PlaygroundToolLocator.MinimumNodeVersion}.",
                PlaygroundToolLocator.NodeInstallRemediation,
                failure.ExitCode),
            PlaygroundFailureKind.NodeProbeTimedOut => CreateFailure(
                PlaygroundInstallFailureKind.NodeProbeTimedOut,
                "Node.js did not return a version within the allowed time.",
                "Check the Node.js installation and try again.",
                failure.ExitCode),
            PlaygroundFailureKind.NodeProbeFailed => CreateFailure(
                PlaygroundInstallFailureKind.NodeProbeFailed,
                "Node.js could not be started for a version probe.",
                "Check that Node.js is available and runnable, then try again.",
                failure.ExitCode),
            PlaygroundFailureKind.NpmNotFound => CreateFailure(
                PlaygroundInstallFailureKind.NpmNotFound,
                "npm was not found on PATH.",
                PlaygroundToolLocator.NodeInstallRemediation,
                failure.ExitCode),
            PlaygroundFailureKind.NpmInvalidVersion => CreateFailure(
                PlaygroundInstallFailureKind.NpmInvalidVersion,
                "npm returned an invalid version.",
                "Install a supported npm version and try again.",
                failure.ExitCode),
            PlaygroundFailureKind.NpmProbeTimedOut => CreateFailure(
                PlaygroundInstallFailureKind.NpmProbeTimedOut,
                "npm did not return a version within the allowed time.",
                "Check the npm installation and try again.",
                failure.ExitCode),
            PlaygroundFailureKind.NpmProbeFailed => CreateFailure(
                PlaygroundInstallFailureKind.NpmProbeFailed,
                "npm could not be started for a version probe.",
                "Check that npm is available and runnable, then try again.",
                failure.ExitCode),
            _ => CreateFailure(
                PlaygroundInstallFailureKind.Prerequisite,
                "A supported Node.js and npm installation could not be detected.",
                PlaygroundToolLocator.NodeInstallRemediation,
                failure?.ExitCode),
        };
    }

    private static PlaygroundInstallException CreateInstallFailure(
        PlaygroundProcessResult result)
    {
        var diagnostics = $"{result.StandardError}\n{result.StandardOutput}";
        var kind = ContainsAny(diagnostics, "EACCES", "EPERM")
            ? PlaygroundInstallFailureKind.Permission
            : ContainsAny(diagnostics, "ENOTFOUND", "ECONNRESET", "ETIMEDOUT")
                ? PlaygroundInstallFailureKind.Network
                : IsNpmNotFound(diagnostics)
                    ? PlaygroundInstallFailureKind.NpmNotFound
                    : PlaygroundInstallFailureKind.GenericInstall;

        return kind switch
        {
            PlaygroundInstallFailureKind.Permission => CreateFailure(
                kind,
                "npm did not have permission to install the playground package.",
                "Use a user-writable npm global prefix or adjust npm permissions, then try again.",
                result.ExitCode),
            PlaygroundInstallFailureKind.Network => CreateFailure(
                kind,
                "npm could not reach the configured package registry.",
                "Check registry connectivity, proxy, and authentication, then try again.",
                result.ExitCode),
            PlaygroundInstallFailureKind.NpmNotFound => CreateFailure(
                kind,
                "The npm executable could not be found while installing the playground package.",
                "Ensure npm is installed and available on PATH, then try again.",
                result.ExitCode),
            _ => CreateFailure(
                PlaygroundInstallFailureKind.GenericInstall,
                "npm could not install the playground package.",
                "Review your npm installation and configuration, then try again.",
                result.ExitCode),
        };
    }

    private static bool IsNpmNotFound(string diagnostics) =>
        diagnostics.Contains("command not found", StringComparison.OrdinalIgnoreCase) ||
        diagnostics.Contains("not recognized as an internal or external command", StringComparison.OrdinalIgnoreCase) ||
        diagnostics.Contains("ENOENT", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string value, params string[] candidates) =>
        candidates.Any(candidate => value.Contains(candidate, StringComparison.OrdinalIgnoreCase));

    private static PlaygroundInstallException CreatePostVerificationFailure() =>
        CreateFailure(
            PlaygroundInstallFailureKind.PostVerification,
            "The playground installation could not be verified.",
            "Restart the terminal and ensure npm's global bin directory is on PATH, then try again.");

    private static PlaygroundInstallException CreateFailure(
        PlaygroundInstallFailureKind kind,
        string message,
        string remediation,
        int? exitCode = null) =>
        new(kind, message, remediation, exitCode);
}

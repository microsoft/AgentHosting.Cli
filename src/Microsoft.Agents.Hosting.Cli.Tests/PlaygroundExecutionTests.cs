using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Core.Playground;
using Microsoft.Agents.Hosting.Cli.Hosting;
using Microsoft.Agents.Hosting.Cli.Rendering;
using Microsoft.Agents.Hosting.Cli.Telemetry;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class PlaygroundExecutionTests
{
    private static readonly Guid ClientId = new("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly LiveTestDestination Target = new(
        "environment",
        "11111111-1111-1111-1111-111111111111",
        "schema",
        "explicit",
        new Uri("https://example.test/agent"));

    [Theory]
    [InlineData("directengine")]
    [InlineData("directline")]
    public async Task JsonIsRejectedBeforeTargetResolutionOrToolDiscovery(string target)
    {
        var doubles = new Doubles();
        var execution = CreateExecution(
            new PlaygroundRequest { Target = target, Json = true },
            doubles);

        var exitCode = await RenderAsync(execution);

        Assert.Equal(ExitCodes.Usage, exitCode);
        Assert.Equal(19001, ((IStreamingFailureResult)execution).ErrorCode);
        Assert.Contains("not yet supported for playground", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, doubles.ResolveCalls);
        Assert.Equal(0, doubles.ClientConfigurationCalls);
        Assert.Equal(0, doubles.LocateCalls);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.Equal(0, doubles.DiscoverCalls);
    }

    [Theory]
    [InlineData("resolve", 11049)]
    [InlineData("client", 12003)]
    [InlineData("locate", 12003)]
    [InlineData("install", 12003)]
    [InlineData("launch", 12003)]
    public async Task TypedFailuresRetainTheirErrorCodeForTelemetry(string stage, int expectedErrorCode)
    {
        AgentHostingException failure = stage == "resolve"
            ? ManagedAgentException.ConnectorNotServed("connector", "environment", [], "list-command")
            : new ClientApplicationConfigurationException("client-configuration");
        var doubles = new Doubles();
        switch (stage)
        {
            case "resolve":
                doubles.Resolve = _ => throw failure;
                break;
            case "client":
                doubles.ClientConfiguration = () => throw failure;
                break;
            case "locate":
                doubles.LocateException = failure;
                break;
            case "install":
                doubles.Tool = null;
                doubles.Install = _ => Task.FromException<PlaygroundTool>(failure);
                break;
            case "launch":
                doubles.LaunchException = failure;
                break;
        }
        var execution = CreateExecution(Request() with { InstallPlayground = true }, doubles);

        Assert.Equal(stage == "resolve" ? ExitCodes.Usage : ExitCodes.Failure, await RenderAsync(execution));

        var result = Assert.IsAssignableFrom<IStreamingFailureResult>(execution);
        Assert.Equal(expectedErrorCode, result.ErrorCode);
    }

    [Theory]
    [InlineData(PlaygroundInstallFailureKind.Prerequisite, 19013)]
    [InlineData(PlaygroundInstallFailureKind.NodeNotFound, 19004)]
    [InlineData(PlaygroundInstallFailureKind.NodeInvalidVersion, 19005)]
    [InlineData(PlaygroundInstallFailureKind.NodeBelowMinimum, 19006)]
    [InlineData(PlaygroundInstallFailureKind.NodeProbeTimedOut, 19008)]
    [InlineData(PlaygroundInstallFailureKind.NodeProbeFailed, 19007)]
    [InlineData(PlaygroundInstallFailureKind.NpmNotFound, 19009)]
    [InlineData(PlaygroundInstallFailureKind.NpmInvalidVersion, 19010)]
    [InlineData(PlaygroundInstallFailureKind.NpmProbeTimedOut, 19012)]
    [InlineData(PlaygroundInstallFailureKind.NpmProbeFailed, 19011)]
    [InlineData(PlaygroundInstallFailureKind.Permission, 19015)]
    [InlineData(PlaygroundInstallFailureKind.Network, 19016)]
    [InlineData(PlaygroundInstallFailureKind.Timeout, 19017)]
    [InlineData(PlaygroundInstallFailureKind.GenericInstall, 19018)]
    [InlineData(PlaygroundInstallFailureKind.PostVerification, 19019)]
    public async Task InstallerFailuresUseRegisteredCodes(PlaygroundInstallFailureKind kind, int expectedCode)
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = true,
            InstallException = new PlaygroundInstallException(kind, "safe failure", "safe remediation", 37),
        };
        var execution = CreateExecution(Request() with { InstallPlayground = true }, doubles);

        Assert.Equal(ExitCodes.Failure, await RenderAsync(execution));
        Assert.Equal(expectedCode, ((IStreamingFailureResult)execution).ErrorCode);
        Assert.Equal(37, doubles.InstallException.ExitCode);
    }

    [Theory]
    [InlineData(PlaygroundLaunchFailureKind.InvalidTool, 19020)]
    [InlineData(PlaygroundLaunchFailureKind.InvalidTarget, 19020)]
    [InlineData(PlaygroundLaunchFailureKind.InvalidClientId, 19020)]
    [InlineData(PlaygroundLaunchFailureKind.InvalidTenantId, 19020)]
    [InlineData(PlaygroundLaunchFailureKind.InvalidLaunchDirectory, 19020)]
    [InlineData(PlaygroundLaunchFailureKind.StartFailed, 19021)]
    [InlineData(PlaygroundLaunchFailureKind.CleanupFailed, 19023)]
    public async Task LauncherFailuresUseRegisteredCodes(PlaygroundLaunchFailureKind kind, int expectedCode)
    {
        var doubles = new Doubles
        {
            LaunchException = new PlaygroundLaunchException(kind, "safe failure", "safe remediation"),
        };
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(ExitCodes.Failure, await RenderAsync(execution));
        Assert.Equal(expectedCode, ((IStreamingFailureResult)execution).ErrorCode);
    }

    [Theory]
    [InlineData(PlaygroundFailureKind.NodeNotFound, 19004)]
    [InlineData(PlaygroundFailureKind.NodeInvalidVersion, 19005)]
    [InlineData(PlaygroundFailureKind.NodeBelowMinimum, 19006)]
    [InlineData(PlaygroundFailureKind.NodeProbeFailed, 19007)]
    [InlineData(PlaygroundFailureKind.NodeProbeTimedOut, 19008)]
    [InlineData(PlaygroundFailureKind.NpmNotFound, 19009)]
    [InlineData(PlaygroundFailureKind.NpmInvalidVersion, 19010)]
    [InlineData(PlaygroundFailureKind.NpmProbeFailed, 19011)]
    [InlineData(PlaygroundFailureKind.NpmProbeTimedOut, 19012)]
    public async Task PrerequisiteRejectionsUseRegisteredCodes(PlaygroundFailureKind kind, int expectedCode)
    {
        var doubles = new Doubles { Tool = null };
        doubles.DetectNpm = _ => Task.FromResult(new PlaygroundToolDiscoveryResult(null,
        [
            new PlaygroundToolRejection("prerequisite", new PlaygroundFailure { Kind = kind, Message = "safe failure" }),
        ]));
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(ExitCodes.Failure, await RenderAsync(execution));
        Assert.Equal(expectedCode, ((IStreamingFailureResult)execution).ErrorCode);
    }

    [Theory]
    [InlineData("resolve", 19025)]
    [InlineData("client", 19020)]
    [InlineData("locate", 19002)]
    [InlineData("locate-timeout", 19003)]
    [InlineData("prerequisite", 19013)]
    [InlineData("prerequisite-timeout", 19008)]
    [InlineData("discover", 19024)]
    [InlineData("launch", 19021)]
    [InlineData("prompt", 19027)]
    [InlineData("declined", 19014)]
    public async Task UntypedFailuresUseStageSpecificCodes(string stage, int expectedCode)
    {
        var doubles = new Doubles();
        switch (stage)
        {
            case "resolve":
                doubles.Resolve = _ => throw new InvalidOperationException("CANARY");
                break;
            case "client":
                doubles.ClientConfiguration = () => throw new InvalidOperationException("CANARY");
                break;
            case "locate":
                doubles.LocateException = new InvalidOperationException("CANARY");
                break;
            case "locate-timeout":
                doubles.LocateException = new TimeoutException("CANARY");
                break;
            case "prerequisite":
                doubles.DetectNode = (_, _) => throw new InvalidOperationException("CANARY");
                break;
            case "prerequisite-timeout":
                doubles.DetectNode = (_, _) => throw new TimeoutException("CANARY");
                break;
            case "discover":
                doubles.Discover = (_, _, _) => throw new InvalidOperationException("CANARY");
                break;
            case "launch":
                doubles.LaunchException = new InvalidOperationException("CANARY");
                break;
            case "prompt":
                doubles.Tool = null;
                doubles.Confirm = (_, _, _) => throw new InvalidOperationException("CANARY");
                break;
            case "declined":
                doubles.Tool = null;
                doubles.PromptOutcome = ConfirmationOutcome.Declined;
                break;
        }
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(stage == "resolve" ? ExitCodes.Usage : ExitCodes.Failure, await RenderAsync(execution));
        Assert.Equal(expectedCode, ((IStreamingFailureResult)execution).ErrorCode);
        Assert.DoesNotContain("CANARY", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TargetIsResolvedBeforeToolDiscovery()
    {
        var doubles = new Doubles();
        doubles.Resolve = _ =>
        {
            doubles.Events.Add("resolve");
            return Target;
        };
        doubles.Locate = _ =>
        {
            doubles.Events.Add("locate");
            return Task.FromResult(Discovery(doubles.Tool));
        };
        doubles.Launch = async (tool, connection, started, _) =>
        {
            doubles.Events.Add("launch");
            doubles.LaunchCalls++;
            doubles.LaunchedClientId = Assert.IsType<PlaygroundConnection.DirectEngine>(connection).ClientId;
            started();
            doubles.StartedObservedBeforeLaunchCompleted = true;
            return 0;
        };

        var execution = CreateExecution(Request(), doubles);
        var exitCode = await RenderAsync(execution);

        Assert.Equal(0, exitCode);
        Assert.Null(((IStreamingFailureResult)execution).ErrorCode);
        Assert.Equal(["resolve", "locate", "launch"], doubles.Events);
    }

    [Fact]
    public async Task WorkingToolChecksNodeWithoutRequiringNpmOrInstallation()
    {
        var doubles = new Doubles { Tool = Tool("0.2.30") };

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles));

        Assert.Equal(0, exitCode);
        Assert.Equal(1, doubles.LocateCalls);
        Assert.Equal(0, doubles.DetectNpmCalls);
        Assert.Equal(1, doubles.DetectNodeCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Equal(1, doubles.LaunchCalls);
        Assert.Equal(ClientId, doubles.LaunchedClientId);
        Assert.Equal(1, doubles.DiscoverCalls);
    }

    [Theory]
    [InlineData(PlaygroundFailureKind.NodeNotFound)]
    [InlineData(PlaygroundFailureKind.NodeBelowMinimum)]
    [InlineData(PlaygroundFailureKind.NodeInvalidVersion)]
    [InlineData(PlaygroundFailureKind.NpmNotFound)]
    public async Task MissingToolChecksPrerequisitesBeforeConsentOrInstallation(PlaygroundFailureKind kind)
    {
        var doubles = new Doubles { Tool = null };
        doubles.DetectNpm = _ => Task.FromResult(new PlaygroundToolDiscoveryResult(null,
        [
            new PlaygroundToolRejection("node", new PlaygroundFailure
            {
                Kind = kind,
                Message = "The prerequisite is unavailable.",
                Remediation = PlaygroundToolLocator.NodeInstallRemediation,
            }),
        ]));

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles));

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Equal(0, doubles.DiscoverCalls);
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.Contains("The prerequisite is unavailable.", doubles.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("22.17.1", doubles.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("https://nodejs.org/en/download", doubles.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("new terminal", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrerequisiteTimeoutStopsBeforeConsentDiscoveryOrLaunch(bool installed)
    {
        var doubles = new Doubles { Tool = installed ? Tool("0.2.30") : null };
        var result = new PlaygroundToolDiscoveryResult(null,
        [
            new PlaygroundToolRejection("node", new PlaygroundFailure
            {
                Kind = PlaygroundFailureKind.NodeProbeTimedOut,
                Message = "Node.js did not return a version.",
            }),
        ]);
        doubles.DetectNpm = _ => Task.FromResult(result);
        doubles.DetectNode = (_, _) => Task.FromResult(result);
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(ExitCodes.Failure, await RenderAsync(execution));
        Assert.Equal(PlaygroundSemanticOutcome.Timeout, execution.SemanticOutcome);
        Assert.Equal(ErrorCodes.Playground.NodeProbeTimedOut, ((IStreamingFailureResult)execution).ErrorCode);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.DiscoverCalls);
        Assert.Equal(0, doubles.LaunchCalls);
    }

    [Fact]
    public async Task InstalledToolWithUnsupportedNodeDoesNotOpenTerminal()
    {
        var doubles = new Doubles();
        doubles.DetectNode = (_, _) => Task.FromResult(new PlaygroundToolDiscoveryResult(null,
        [
            new PlaygroundToolRejection("node", new PlaygroundFailure
            {
                Kind = PlaygroundFailureKind.NodeBelowMinimum,
                Message = "Node.js version 20.0.0 is below the required minimum 22.17.1.",
                Remediation = PlaygroundToolLocator.NodeInstallRemediation,
            }),
        ]));

        Assert.Equal(ExitCodes.Failure, await RenderAsync(CreateExecution(Request(), doubles)));
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Equal(0, doubles.DiscoverCalls);
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.Contains("20.0.0", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrerequisiteProbeExceptionIsSanitized(bool timeout)
    {
        var doubles = new Doubles();
        doubles.DetectNode = (_, _) =>
        {
            if (timeout)
            {
                throw new TimeoutException("CANARY-private-probe-output");
            }

            throw new InvalidOperationException("CANARY-private-probe-output");
        };
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(ExitCodes.Failure, await RenderAsync(execution));
        Assert.Equal(timeout ? PlaygroundSemanticOutcome.Timeout : PlaygroundSemanticOutcome.None,
            execution.SemanticOutcome);
        Assert.DoesNotContain("CANARY", doubles.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("https://nodejs.org/en/download", doubles.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, doubles.LaunchCalls);
    }

    [Fact]
    public async Task PrerequisiteCancellationStopsBeforeConsentOrLaunch()
    {
        using var cancellation = new CancellationTokenSource();
        var doubles = new Doubles { Tool = null };
        doubles.DetectNpm = _ =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<PlaygroundToolDiscoveryResult>(cancellation.Token);
        };
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(130, await RenderAsync(execution, cancellation.Token));
        Assert.Equal(PlaygroundSemanticOutcome.Cancellation, execution.SemanticOutcome);
        Assert.Null(((IStreamingFailureResult)execution).ErrorCode);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.LaunchCalls);
    }

    [Fact]
    public async Task DiscoveredEndpointIsPassedToLauncherWithNonInteractivePreference()
    {
        var doubles = new Doubles();
        var endpoint = new Uri("https://example.test/discovered");
        doubles.Discover = (target, nonInteractive, _) =>
        {
            Assert.True(nonInteractive);
            return Task.FromResult(target with { Endpoint = endpoint });
        };
        doubles.Launch = (_, connection, _, _) =>
        {
            Assert.Equal(endpoint, Assert.IsType<PlaygroundConnection.DirectEngine>(connection).Target.Endpoint);
            return Task.FromResult(0);
        };

        Assert.Equal(0, await RenderAsync(CreateExecution(Request() with { NonInteractive = true }, doubles)));
    }

    [Fact]
    public async Task EndpointDiscoveryFailureStopsBeforeLaunchingAndDoesNotExposeResponse()
    {
        var doubles = new Doubles
        {
            Discover = (_, _, _) => throw new HttpRequestException("CANARY-secret-discovery-response"),
        };

        Assert.Equal(ExitCodes.Failure, await RenderAsync(CreateExecution(Request(), doubles)));
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.Contains("endpoint could not be discovered", doubles.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("CANARY", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EndpointDiscoveryCancellationStopsBeforeLaunching()
    {
        using var cancellation = new CancellationTokenSource();
        var doubles = new Doubles
        {
            Discover = (_, _, _) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<LiveTestDestination>(cancellation.Token);
            },
        };
        var execution = CreateExecution(Request(), doubles);

        Assert.Equal(130, await RenderAsync(execution, cancellation.Token));
        Assert.Equal(PlaygroundSemanticOutcome.Cancellation, execution.SemanticOutcome);
        Assert.Equal(0, doubles.LaunchCalls);
    }

    [Fact]
    public async Task InteractiveMissingToolPromptsEvenWhenInstallSwitchIsSet()
    {
        var doubles = new Doubles
        {
            IsInputRedirected = false,
            Tool = null,
            InstallTool = Tool("0.2.30"),
            PromptOutcome = ConfirmationOutcome.Confirmed,
        };

        var exitCode = await RenderAsync(CreateExecution(
            Request() with { InstallPlayground = true },
            doubles));

        Assert.Equal(0, exitCode);
        Assert.Equal(1, doubles.PromptCalls);
        Assert.Equal("install", doubles.ExpectedResponse);
        Assert.Contains("@microsoft/m365agentsplayground@latest", doubles.PromptDetail, StringComparison.Ordinal);
        Assert.Equal(1, doubles.InstallCalls);
        Assert.Equal(1, doubles.LaunchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulInstallClearsRecoveredDiscoveryError(bool belowMinimum)
    {
        var doubles = new Doubles
        {
            Tool = null,
            DiscoveryResult = belowMinimum
                ? BelowMinimumDiscovery()
                : Discovery(null),
            InstallTool = Tool("0.2.30"),
            IsInputRedirected = true,
        };

        var execution = CreateExecution(
            Request() with { InstallPlayground = true, NonInteractive = true },
            doubles);
        var exitCode = await RenderAsync(execution);

        Assert.Equal(0, exitCode);
        var details = Assert.IsType<PlaygroundTelemetryDetails>(Assert.Single(doubles.Telemetry));
        Assert.Null(((IStreamingFailureResult)execution).ErrorCode);
        Assert.Equal(PlaygroundInstallResult.Installed, details.InstallResult);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NonInteractiveOrRedirectedInvocationDeclinesWithoutExplicitInstall(
        bool nonInteractive,
        bool redirected)
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = redirected,
        };

        var exitCode = await RenderAsync(CreateExecution(
            Request() with { NonInteractive = nonInteractive },
            doubles));

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Contains("--install-playground", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitInstallAllowsUnattendedInstallationWithoutPrompt()
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = true,
            InstallTool = Tool("0.2.30"),
        };

        var execution = CreateExecution(
            Request() with { InstallPlayground = true, NonInteractive = true },
            doubles);
        var exitCode = await RenderAsync(execution);

        Assert.Equal(0, exitCode);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(1, doubles.InstallCalls);
        Assert.Equal(1, doubles.LaunchCalls);
    }

    [Fact]
    public async Task InteractiveDeclineReturnsGuidanceWithoutInstalling()
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = false,
            PromptOutcome = ConfirmationOutcome.Declined,
        };

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles));

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Equal(1, doubles.PromptCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Contains("not authorized", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
        var details = Assert.IsType<PlaygroundTelemetryDetails>(Assert.Single(doubles.Telemetry));
        Assert.Equal(PlaygroundInstallResult.Declined, details.InstallResult);
    }

    [Fact]
    public async Task InstallerTimeoutUsesTimeoutTelemetryCategory()
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = true,
            InstallException = new PlaygroundInstallException(
                PlaygroundInstallFailureKind.Timeout,
                "safe timeout",
                "safe remediation"),
        };

        var execution = CreateExecution(
            Request() with { InstallPlayground = true, NonInteractive = true },
            doubles);
        var exitCode = await RenderAsync(execution);

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Equal(ErrorCodes.Playground.InstallTimedOut, ((IStreamingFailureResult)execution).ErrorCode);
        Assert.Equal(
            CommandTelemetryOutcome.Timeout,
            CommandTreeBuilder.StreamingOutcome(execution, exitCode));
    }

    [Fact]
    public async Task LocateTimeoutUsesTimeoutHostOutcome()
    {
        var doubles = new Doubles
        {
            LocateException = new TimeoutException(),
        };
        var execution = CreateExecution(Request(), doubles);

        var exitCode = await RenderAsync(execution);

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Equal(
            CommandTelemetryOutcome.Timeout,
            CommandTreeBuilder.StreamingOutcome(execution, exitCode));
    }

    [Fact]
    public async Task InvalidClientConfigurationIsResolvedBeforeInstallationConsent()
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = false,
            ClientConfiguration = () => throw new InvalidOperationException("invalid client"),
        };

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles));

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Contains("client configuration", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolverCancellationIsNotReclassifiedAsUsage()
    {
        var doubles = new Doubles();
        using var cancellation = new CancellationTokenSource();
        doubles.Resolve = _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles), cancellation.Token);

        Assert.Equal(130, exitCode);
        Assert.Equal(0, doubles.LocateCalls);
    }

    [Fact]
    public async Task HumanOutputDisclosesLiveEffectsDeviceCodeAndSelectedTool()
    {
        var doubles = new Doubles { Tool = Tool("0.2.30") };

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles));
        var output = doubles.Output.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("real effects", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("device code", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(doubles.Tool!.SelectedPath, output, StringComparison.Ordinal);
        Assert.Contains(doubles.Tool.Version.ToString(), output, StringComparison.Ordinal);
        Assert.Contains("process started", output, StringComparison.OrdinalIgnoreCase);
        Assert.True(doubles.StartedObservedBeforeLaunchCompleted);
    }

    [Fact]
    public async Task PlainOutputSuppressesOptionalProcessStartedProgress()
    {
        var doubles = new Doubles { Tool = Tool("0.2.30") };

        var exitCode = await RenderAsync(
            CreateExecution(Request() with { Plain = true }, doubles));
        var output = doubles.Output.ToString();

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("process started", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("real effects", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("device code", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(doubles.Tool!.SelectedPath, output, StringComparison.Ordinal);
        Assert.Contains(doubles.Tool.Version.ToString(), output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LauncherFailureIsSafeAndDoesNotExposeExceptionDetails()
    {
        var doubles = new Doubles
        {
            Tool = Tool("0.2.30"),
            LaunchException = new InvalidOperationException("secret C:\\private\\path"),
        };

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles));

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Contains("process", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancellationReturns130AndDoesNotExposeExceptionDetails()
    {
        var doubles = new Doubles
        {
            Tool = Tool("0.2.30"),
            LaunchException = new OperationCanceledException("secret cancellation"),
        };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exitCode = await RenderAsync(CreateExecution(Request(), doubles), cancellation.Token);

        Assert.Equal(130, exitCode);
        Assert.DoesNotContain("secret", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("directengine")]
    [InlineData("DIRECTENGINE")]
    public async Task ExplicitDirectEnginePreservesResolutionAndClientConfiguration(string target)
    {
        var doubles = new Doubles();

        var exitCode = await RenderAsync(CreateExecution(Request() with { Target = target }, doubles));

        Assert.Equal(0, exitCode);
        Assert.Equal(1, doubles.ResolveCalls);
        Assert.Equal(1, doubles.ClientConfigurationCalls);
        var connection = Assert.IsType<PlaygroundConnection.DirectEngine>(doubles.LaunchedConnection);
        Assert.Equal(Target, connection.Target);
        Assert.Equal(ClientId, connection.ClientId);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task DirectLineLaunchesWithoutResolvingTargetOrClient(
        bool install,
        bool plain,
        bool uppercase)
    {
        var doubles = new Doubles
        {
            Resolve = _ => throw new InvalidOperationException("resolver must not run"),
            ClientConfiguration = () => throw new InvalidOperationException("client must not run"),
            Discover = (_, _, _) => throw new InvalidOperationException("endpoint discovery must not run"),
        };
        if (install)
        {
            doubles.Tool = null;
        }

        var exitCode = await RenderAsync(CreateExecution(new PlaygroundRequest
        {
            Target = uppercase ? "DIRECTLINE" : "directline",
            Plain = plain,
            InstallPlayground = install,
        }, doubles));

        Assert.Equal(0, exitCode);
        Assert.IsType<PlaygroundConnection.DirectLine>(doubles.LaunchedConnection);
        Assert.Equal(0, doubles.ClientConfigurationCalls);
        Assert.Equal(0, doubles.DiscoverCalls);
        Assert.Equal(install ? 1 : 0, doubles.InstallCalls);
        Assert.Equal(install ? 1 : 0, doubles.PromptCalls);
        Assert.Contains("real effects", doubles.Output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("masked terminal prompt", doubles.Output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("device code", doubles.Output.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(!plain, doubles.Output.ToString().Contains("process started", StringComparison.OrdinalIgnoreCase));
        Assert.Single(doubles.Telemetry);
    }

    public static TheoryData<PlaygroundRequest> InvalidRequests => new()
    {
        new PlaygroundRequest { Target = "unsupported-private-value" },
        new PlaygroundRequest { Target = "directline", Project = "private-project" },
        new PlaygroundRequest { Target = "directline", AgentId = "private-id" },
        new PlaygroundRequest { Target = "directline", AgentName = "private-name" },
        new PlaygroundRequest { Target = "directline", SchemaName = "private-schema" },
        new PlaygroundRequest { Target = "directline", DeploymentId = "private-id" },
        new PlaygroundRequest { Target = "directline", DeploymentName = "private-name" },
        new PlaygroundRequest { Target = "directline", EnvironmentId = "private-environment" },
        new PlaygroundRequest { Target = "directline", Tenant = "private-tenant" },
        new PlaygroundRequest { Target = "directline", Project = "" },
        new PlaygroundRequest { Target = "directline", NonInteractive = true },
        new PlaygroundRequest { Target = "directline", NonInteractive = true, InstallPlayground = true },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task InvalidTransportOptionsFailBeforeAnySideEffects(PlaygroundRequest request)
    {
        var doubles = new Doubles { Tool = null };
        var execution = CreateExecution(request, doubles);

        var exitCode = await RenderAsync(execution);

        Assert.Equal(ExitCodes.Usage, exitCode);
        Assert.Equal(0, doubles.ResolveCalls);
        Assert.Equal(0, doubles.ClientConfigurationCalls);
        Assert.Equal(0, doubles.LocateCalls);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.Equal(0, doubles.DiscoverCalls);
        Assert.Empty(doubles.Output.ToString());
        Assert.DoesNotContain("private", doubles.Error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CommandTelemetryOutcome.Usage, CommandTreeBuilder.StreamingOutcome(execution, exitCode));
        Assert.Equal(ErrorCodes.Playground.UnsupportedInvocation, ((IStreamingFailureResult)execution).ErrorCode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DirectLineRejectsRedirectedConsoleBeforeInstallation(bool input, bool output)
    {
        var doubles = new Doubles
        {
            Tool = null,
            IsInputRedirected = input,
            IsOutputRedirected = output,
        };

        var exitCode = await RenderAsync(CreateExecution(new PlaygroundRequest
        {
            Target = "directline",
            InstallPlayground = true,
        }, doubles));

        Assert.Equal(ExitCodes.Usage, exitCode);
        Assert.Equal(0, doubles.ResolveCalls);
        Assert.Equal(0, doubles.ClientConfigurationCalls);
        Assert.Equal(0, doubles.LocateCalls);
        Assert.Equal(0, doubles.InstallCalls);
        Assert.Equal(0, doubles.PromptCalls);
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.Contains("interactive terminal for both input and output", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(37)]
    [InlineData(130)]
    public async Task DirectLinePreservesIndependentChildExitCode(int childExitCode)
    {
        var doubles = new Doubles { Launch = (_, _, _, _) => Task.FromResult(childExitCode) };
        var execution = CreateExecution(new PlaygroundRequest { Target = "directline" }, doubles);

        Assert.Equal(childExitCode, await RenderAsync(execution));
        Assert.Equal(19022, ((IStreamingFailureResult)execution).ErrorCode);
        Assert.Single(doubles.Telemetry);
    }

    [Fact]
    public async Task DirectLineFailureDoesNotExposeNativeErrorDetails()
    {
        var doubles = new Doubles
        {
            LaunchException = new InvalidOperationException("private-token-endpoint-and-secret"),
        };

        Assert.Equal(ExitCodes.Failure, await RenderAsync(CreateExecution(
            new PlaygroundRequest { Target = "directline" }, doubles)));
        Assert.DoesNotContain("private", doubles.Error.ToString(), StringComparison.Ordinal);
    }

    private static PlaygroundRequest Request() => new()
    {
        SchemaName = "schema",
        EnvironmentId = "environment",
        Tenant = "11111111-1111-1111-1111-111111111111",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedDirectLineUsesAmsAfterPrerequisitesWithoutMcsAuthentication(bool byName)
    {
        var doubles = new Doubles { IsInputRedirected = true, IsOutputRedirected = true };
        var request = new PlaygroundRequest
        {
            Target = "directline",
            AgentId = byName ? null : "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            AgentName = byName ? "hosted-agent" : null,
            DeploymentId = byName ? null : "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
            DeploymentName = byName ? "dev" : null,
            EnvironmentId = "home",
            NonInteractive = true,
        };
        doubles.CreateConversation = (actual, token) =>
        {
            Assert.Equal(request, actual);
            Assert.Equal(1, doubles.DetectNodeCalls);
            Assert.Equal(0, doubles.ResolveCalls);
            Assert.Equal(0, doubles.ClientConfigurationCalls);
            Assert.Equal(0, doubles.DiscoverCalls);
            return Task.FromResult<PlaygroundConnection>(Conversation());
        };

        Assert.Equal(0, await RenderAsync(CreateExecution(request, doubles)));
        Assert.Equal(1, doubles.ConversationCalls);
        var launched = Assert.IsType<PlaygroundConnection.Conversation>(doubles.LaunchedConnection);
        Assert.Equal(Conversation().Session, launched.Session);
        Assert.Equal("dl_test", launched.UserId);
        Assert.DoesNotContain("CANARY", doubles.Output.ToString() + doubles.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("masked terminal prompt", doubles.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostedDirectLineUpgradesAnOlderPlaygroundBeforeRequestingAToken()
    {
        var doubles = new Doubles
        {
            Tool = Tool("0.2.30"),
            InstallTool = Tool("0.2.31"),
        };
        var request = HostedRequest() with { NonInteractive = true, InstallPlayground = true };
        doubles.CreateConversation = (_, _) =>
        {
            Assert.Equal(1, doubles.InstallCalls);
            return Task.FromResult<PlaygroundConnection>(Conversation());
        };

        Assert.Equal(0, await RenderAsync(CreateExecution(request, doubles)));
        Assert.Equal(1, doubles.ConversationCalls);
        Assert.Equal(1, doubles.LaunchCalls);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("prerequisite")]
    [InlineData("install-declined")]
    [InlineData("conflicting-agent")]
    [InlineData("conflicting-deployment")]
    [InlineData("project")]
    [InlineData("schema")]
    [InlineData("tenant")]
    [InlineData("missing-agent")]
    [InlineData("missing-deployment")]
    [InlineData("site-only")]
    public async Task HostedDirectLineDoesNotMintTokensForRejectedInvocations(string reason)
    {
        var doubles = new Doubles();
        var request = HostedRequest();
        request = reason switch
        {
            "json" => request with { Json = true },
            "conflicting-agent" => request with { AgentName = "conflicting" },
            "conflicting-deployment" => request with { DeploymentName = "conflicting" },
            "project" => request with { Project = "private-project" },
            "schema" => request with { SchemaName = "private-schema" },
            "tenant" => request with { Tenant = "private-tenant" },
            "missing-agent" => request with { AgentId = null },
            "missing-deployment" => request with { DeploymentId = null },
            "site-only" => new PlaygroundRequest { Target = "directline", SiteName = "web" },
            _ => request,
        };
        if (reason == "prerequisite")
        {
            doubles.DetectNode = (_, _) => Task.FromResult(Discovery(null));
        }
        if (reason == "install-declined")
        {
            doubles.Tool = null;
            doubles.PromptOutcome = ConfirmationOutcome.Declined;
        }

        Assert.NotEqual(0, await RenderAsync(CreateExecution(request, doubles)));
        Assert.Equal(0, doubles.ConversationCalls);
        Assert.Equal(0, doubles.LaunchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedDirectLineProviderFailuresDoNotLaunchOrExposeCredentials(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var doubles = new Doubles();
        doubles.CreateConversation = (_, token) =>
        {
            if (cancel)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("CANARY-token-and-response");
        };

        var exitCode = await RenderAsync(CreateExecution(HostedRequest(), doubles), cancellation.Token);

        Assert.Equal(cancel ? 130 : ExitCodes.Failure, exitCode);
        Assert.Equal(1, doubles.ConversationCalls);
        Assert.Equal(0, doubles.LaunchCalls);
        Assert.DoesNotContain("CANARY", doubles.Output.ToString() + doubles.Error, StringComparison.Ordinal);
    }

    private static PlaygroundRequest HostedRequest() => new()
    {
        Target = "directline",
        AgentId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
        DeploymentId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
    };

    private static PlaygroundConnection.Conversation Conversation() => new(
        new DeploymentChannelToken
        {
            Token = "CANARY-token",
            ConversationId = "CANARY-conversation",
            Endpoint = "https://directline.botframework.com",
            ExpiresInSeconds = 3600,
            SiteName = "default",
        },
        "dl_test",
        DateTimeOffset.UtcNow);

    private static PlaygroundExecution CreateExecution(PlaygroundRequest request, Doubles doubles) =>
        new(
            request,
            doubles.Resolve,
            doubles.Discover,
            doubles.Locator,
            doubles.Installer,
            doubles.Launcher,
            doubles.Confirmation,
            () =>
            {
                doubles.ClientConfigurationCalls++;
                return doubles.ClientConfiguration();
            },
            () => doubles.IsInputRedirected,
            () => doubles.IsOutputRedirected,
            details => doubles.Telemetry.Add(details),
            (actual, token) =>
            {
                doubles.ConversationCalls++;
                return doubles.CreateConversation(actual, token);
            });

    private static async Task<int> RenderAsync(
        PlaygroundExecution execution,
        CancellationToken cancellationToken = default)
    {
        var doubles = Doubles.Current;
        return await execution.RenderAsync(
            doubles.Output,
            doubles.Error,
            color: false,
            cancellationToken);
    }

    private static PlaygroundTool Tool(string version) =>
        new(
            @"C:\tools\agentsplayground.cmd",
            ["agentsplayground.js"],
            @"C:\tools\agentsplayground.cmd",
            PlaygroundVersion.Parse(version));

    private static PlaygroundToolDiscoveryResult Discovery(PlaygroundTool? tool) =>
        new(tool, []);

    private static PlaygroundToolDiscoveryResult BelowMinimumDiscovery() =>
        new(
            null,
            [
                new PlaygroundToolRejection(
                    @"C:\tools\agentsplayground.cmd",
                    new PlaygroundFailure
                    {
                        Kind = PlaygroundFailureKind.BelowMinimum,
                        Message = "below minimum",
                        Remediation = "install a newer version",
                    }),
            ]);

    private sealed class Doubles
    {
        private static readonly AsyncLocal<Doubles?> CurrentValue = new();

        public Doubles()
        {
            CurrentValue.Value = this;
            Resolve = _ =>
            {
                ResolveCalls++;
                return Target;
            };
            Discover = (target, _, _) =>
            {
                DiscoverCalls++;
                return Task.FromResult(target);
            };
            Locate = _ =>
            {
                LocateCalls++;
                return LocateException is { } failure
                    ? Task.FromException<PlaygroundToolDiscoveryResult>(failure)
                    : Task.FromResult(DiscoveryResult ?? Discovery(Tool));
            };
            DetectNpm = _ =>
            {
                DetectNpmCalls++;
                return Task.FromResult(Discovery(InstallTool));
            };
            DetectNode = (tool, _) =>
            {
                DetectNodeCalls++;
                Assert.Same(Tool, tool);
                return Task.FromResult(Discovery(Tool));
            };
            Install = _ =>
            {
                InstallCalls++;
                return InstallException is { } failure
                    ? Task.FromException<PlaygroundTool>(failure)
                    : Task.FromResult(InstallTool!);
            };
            Launch = async (tool, connection, started, _) =>
            {
                LaunchCalls++;
                LaunchedConnection = connection;
                if (connection is PlaygroundConnection.DirectEngine engine)
                {
                    LaunchedClientId = engine.ClientId;
                }
                started();
                StartedObservedBeforeLaunchCompleted = true;
                return 0;
            };
            Confirm = (detail, response, _) =>
            {
                PromptCalls++;
                PromptDetail = detail;
                ExpectedResponse = response;
                return Task.FromResult(PromptOutcome);
            };
            ClientConfiguration = () => AgentHostClientAppConfiguration.Create(
                ClientId.ToString("D"),
                new RuntimePlatformInfo());
        }

        public Func<LiveTestRequest, LiveTestDestination> Resolve { get; set; }
        public int ConversationCalls { get; set; }
        public Func<PlaygroundRequest, CancellationToken, Task<PlaygroundConnection>> CreateConversation { get; set; } =
            (_, _) => Task.FromResult<PlaygroundConnection>(Conversation());
        public Func<LiveTestDestination, bool, CancellationToken, Task<LiveTestDestination>> Discover { get; set; }
        public Func<AgentHostClientAppConfiguration> ClientConfiguration { get; set; }
        public Func<CancellationToken, Task<PlaygroundToolDiscoveryResult>> Locate { get; set; }
        public Func<CancellationToken, Task<PlaygroundToolDiscoveryResult>> DetectNpm { get; set; }
        public Func<PlaygroundTool?, CancellationToken, Task<PlaygroundToolDiscoveryResult>> DetectNode { get; set; }
        public Func<CancellationToken, Task<PlaygroundTool>> Install { get; set; }
        public Func<PlaygroundTool, PlaygroundConnection, Action, CancellationToken, Task<int>> Launch { get; set; }
        public Func<string, string, CancellationToken, Task<ConfirmationOutcome>> Confirm { get; set; }
        public IPlaygroundToolLocator Locator => new DelegateLocator(Locate, DetectNpm, DetectNode);
        public IPlaygroundGlobalInstaller Installer => new DelegateInstaller(Install);
        public IPlaygroundLauncher Launcher => new DelegateLauncher(Launch, this);
        public IConfirmationPrompt Confirmation => new DelegateConfirmation(Confirm);
        public PlaygroundTool? Tool { get; set; } = Tool("0.2.31");
        public PlaygroundTool? InstallTool { get; set; } = Tool("0.2.31");
        public PlaygroundToolDiscoveryResult? DiscoveryResult { get; set; }
        public Exception? LocateException { get; set; }
        public bool IsInputRedirected { get; set; }
        public bool IsOutputRedirected { get; set; }
        public ConfirmationOutcome PromptOutcome { get; set; } = ConfirmationOutcome.Confirmed;
        public Exception? LaunchException { get; set; }
        public PlaygroundInstallException? InstallException { get; set; }
        public int ResolveCalls { get; set; }
        public int DiscoverCalls { get; set; }
        public int ClientConfigurationCalls { get; set; }
        public int LocateCalls { get; set; }
        public int DetectNpmCalls { get; set; }
        public int DetectNodeCalls { get; set; }
        public int InstallCalls { get; set; }
        public int PromptCalls { get; set; }
        public int LaunchCalls { get; set; }
        public Guid LaunchedClientId { get; set; }
        public PlaygroundConnection? LaunchedConnection { get; set; }
        public bool StartedObservedBeforeLaunchCompleted { get; set; }
        public string PromptDetail { get; set; } = string.Empty;
        public string ExpectedResponse { get; set; } = string.Empty;
        public List<string> Events { get; } = [];
        public StringWriter Output { get; } = new();
        public StringWriter Error { get; } = new();
        public List<object> Telemetry { get; } = [];

        public static Doubles Current => CurrentValue.Value
            ?? throw new InvalidOperationException("Test doubles are not installed.");

        private sealed class DelegateLauncher(
            Func<PlaygroundTool, PlaygroundConnection, Action, CancellationToken, Task<int>> callback,
            Doubles owner) : IPlaygroundLauncher
        {
            public Task<int> RunAsync(
                PlaygroundTool tool,
                PlaygroundConnection connection,
                Action started,
                CancellationToken cancellationToken) =>
                owner.LaunchException is { } failure
                    ? Task.FromException<int>(failure)
                    : callback(tool, connection, started, cancellationToken);
        }

        private sealed class DelegateInstaller(
            Func<CancellationToken, Task<PlaygroundTool>> callback) : IPlaygroundGlobalInstaller
        {
            public Task<PlaygroundTool> InstallAsync(CancellationToken cancellationToken, PlaygroundVersion? minimumVersion = null) =>
                callback(cancellationToken);
        }

        private sealed class DelegateConfirmation(
            Func<string, string, CancellationToken, Task<ConfirmationOutcome>> callback) : IConfirmationPrompt
        {
            public Task<ConfirmationOutcome> ConfirmAsync(
                string detail,
                string expectedResponse,
                CancellationToken cancellationToken) =>
                callback(detail, expectedResponse, cancellationToken);
        }
    }

    private sealed class DelegateLocator(
        Func<CancellationToken, Task<PlaygroundToolDiscoveryResult>> locate,
        Func<CancellationToken, Task<PlaygroundToolDiscoveryResult>> detectNpm,
        Func<PlaygroundTool?, CancellationToken, Task<PlaygroundToolDiscoveryResult>> detectNode) : IPlaygroundToolLocator
    {
        public async Task<PlaygroundToolDiscoveryResult> LocateAsync(
            CancellationToken cancellationToken,
            PlaygroundVersion? minimumVersion = null)
        {
            var result = await locate(cancellationToken);
            return result.Tool is { } tool && minimumVersion is { } required && tool.Version < required
                ? new PlaygroundToolDiscoveryResult(null, result.Rejections)
                : result;
        }

        public Task<PlaygroundToolDiscoveryResult> DetectNpmAsync(CancellationToken cancellationToken) =>
            detectNpm(cancellationToken);

        public Task<PlaygroundToolDiscoveryResult> DetectNodeAsync(
            PlaygroundTool? playground,
            CancellationToken cancellationToken) =>
            detectNode(playground, cancellationToken);
    }
}

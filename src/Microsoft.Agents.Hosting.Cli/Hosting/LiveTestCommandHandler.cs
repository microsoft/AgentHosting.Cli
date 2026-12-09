using Microsoft.Agents.Hosting.Cli.Auth;
using Microsoft.Agents.Hosting.Cli.CopilotStudio.AskClient;
using Microsoft.Agents.Hosting.Cli.Core.Http;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Rendering;

namespace Microsoft.Agents.Hosting.Cli.Hosting;

/// <summary>Creates a lazy output-owning operation; no sign-in or network work occurs in dispatch.</summary>
public sealed class LiveTestCommandHandler(
    LiveTestTargetResolver resolver,
    MsalLiveTestTokenProvider tokens,
    HttpDiagnostics? httpDiagnostics = null) : ICommandHandler<LiveTestRequest, ILiveTestStreamingResult>
{
    public Task<ILiveTestStreamingResult> HandleAsync(LiveTestRequest request, CancellationToken cancellationToken)
    {
        MsalLiveTestTokenProvider? captured = null;
        return Task.FromResult<ILiveTestStreamingResult>(
            new LiveTestExecution(request,
                resolver.Resolve,
                async (target, nonInteractive, token) =>
                {
                    captured ??= await tokens.CaptureAsync(token).ConfigureAwait(false);
                    return await captured.AcquireTokenAsync(target.TenantId, nonInteractive, token).ConfigureAwait(false);
                },
                (target, _, token) => new McsLiveTestSession(
                    new McsLiveTestTarget(
                        target.EnvironmentId,
                        target.TenantId,
                        target.SchemaName) { PrincipalType = (captured ?? throw new InvalidOperationException("Live-test authentication was not captured.")).PrincipalType },
                    captured,
                    transport: null,
                    cancellationToken: token,
                    httpDiagnostics: httpDiagnostics ?? HttpDiagnostics.Disabled)));
    }
}

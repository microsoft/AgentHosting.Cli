using System.Collections.Concurrent;
using Microsoft.Agents.Hosting.Cli.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Diagnostics;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Telemetry;

namespace Microsoft.Agents.Hosting.Cli.Hosting;

internal sealed class CapturedConnectionConsentFlow(
    Func<CopilotEnvironmentContext, ConnectionConsentLadder> createFlow) : IConnectionConsentFlow
{
    public async Task<ConnectionConsentResult> CreateConnectionAsync(CopilotEnvironmentContext environment, string connectorId,
        bool openBrowser, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        cancellationToken.ThrowIfCancellationRequested();
        if (environment.Context is { } context)
        {
            PowerAppsServiceTarget.RequireContext(context);
            if (context.Profile.PrincipalType != AuthPrincipalType.User)
                throw new UserPrincipalRequiredException();
        }
        using var flow = createFlow(environment);
        return await flow.CreateConnectionAsync(environment, connectorId, openBrowser, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class CapturedProfileClients(
    HttpClient http, IProfileResourceTokenProvider tokens, AuthProfile? bootstrapProfile)
    : IProfileEnvironmentClientFactory, IEnvironmentResolutionContextObserver
{
    private readonly ProfilePowerPlatformEnvironmentClientFactory _factory = new(http, tokens);
    private sealed record ContextKey(string Profile, long Revision, PowerPlatformApiTargetConfig Target);
    private readonly ConcurrentDictionary<(string Environment, string Tenant),
        ConcurrentDictionary<ContextKey, EnvironmentResolutionContext>> _contexts = new();
    private EnvironmentResolutionContext? _current = bootstrapProfile is null ? null
        : new(bootstrapProfile, PowerPlatformApiTargetSelection.TargetFor(bootstrapProfile.Cloud, bootstrapProfile.Ring));
    private int _sovereignContextObserved;
    private PowerPlatformApiTargetConfig? _productTarget;
    private int _productTargetConflict;
    private CommandTelemetryProfileSnapshot? _activeInventoryProfile;
    private int _inventoryProfileConflict;

    internal EnvironmentResolutionContext? Current => Volatile.Read(ref _current);
    internal bool HasSovereignContext => Volatile.Read(ref _sovereignContextObserved) != 0;
    internal bool MatchesProductTarget(PowerPlatformApiTargetConfig target)
    {
        var productTarget = Volatile.Read(ref _productTarget);
        return Volatile.Read(ref _productTargetConflict) == 0
            && (productTarget is null || productTarget.Cloud == target.Cloud && productTarget.Ring == target.Ring);
    }

    internal bool MatchesActiveInventoryProfile(CommandTelemetryProfileSnapshot snapshot)
    {
        var inventory = Volatile.Read(ref _activeInventoryProfile);
        return Volatile.Read(ref _inventoryProfileConflict) == 0
            && (inventory is null || inventory.Profile is { } profile && snapshot.MatchesProfile(profile));
    }

    internal EnvironmentResolutionContext? For(ResolvedEnvironmentTarget target)
    {
        if (_contexts.TryGetValue((target.EnvironmentId.ToUpperInvariant(), target.TenantId.ToUpperInvariant()), out var matches))
        {
            var snapshot = matches.Values.Take(2).ToArray();
            return snapshot.Length == 1 ? snapshot[0] : null;
        }
        return null;
    }

    internal void Capture(ResolvedEnvironmentTarget target, EnvironmentResolutionContext context)
    {
        CaptureCurrent(context);
        _contexts.GetOrAdd((target.EnvironmentId.ToUpperInvariant(), target.TenantId.ToUpperInvariant()),
            _ => new())[new(context.Profile.ProfileId, context.Profile.Revision, context.Target)] = context;
    }

    public IEnvironmentClient CreateClient(EnvironmentResolutionContext context)
    {
        CaptureCurrent(context);
        if (context.Profile.IsActive)
        {
            var snapshot = CommandTelemetryProfileSnapshot.FromProfile(context.Profile);
            var previous = Interlocked.CompareExchange(ref _activeInventoryProfile, snapshot, null);
            if (previous is not null && !previous.MatchesProfile(context.Profile))
                Interlocked.Exchange(ref _inventoryProfileConflict, 1);
        }
        return new CapturedInventory(_factory.CreateClient(context), context, _contexts);
    }

    public void ObserveContext(EnvironmentResolutionContext context) => CaptureCurrent(context);

    private void CaptureCurrent(EnvironmentResolutionContext context)
    {
        if (context.Target.Cloud != CloudInstance.Public || context.Profile.Cloud != CloudInstance.Public)
            Interlocked.Exchange(ref _sovereignContextObserved, 1);
        var previous = Interlocked.CompareExchange(ref _productTarget, context.Target, null);
        if (previous is not null && (previous.Cloud != context.Target.Cloud || previous.Ring != context.Target.Ring))
            Interlocked.Exchange(ref _productTargetConflict, 1);
        Volatile.Write(ref _current, context);
    }

    private sealed class CapturedInventory(IEnvironmentClient inner, EnvironmentResolutionContext context,
        ConcurrentDictionary<(string Environment, string Tenant),
            ConcurrentDictionary<ContextKey, EnvironmentResolutionContext>> contexts) : IEnvironmentClient
    {
        public async Task<IReadOnlyList<PowerPlatformEnvironment>> ListEnvironmentsAsync(CancellationToken cancellationToken)
        {
            var environments = await inner.ListEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var environment in environments)
                contexts.GetOrAdd((environment.EnvironmentId.ToUpperInvariant(), environment.TenantId.ToUpperInvariant()),
                    _ => new())[new(context.Profile.ProfileId, context.Profile.Revision, context.Target)] = context;
            return environments;
        }
    }
}

internal sealed class CapturedProfileEnvironmentObserver(
    CapturedProfileClients contexts, IResolvedEnvironmentObserver inner) : IProfileResolvedEnvironmentObserver
{
    public bool IsObservationEnabled => inner.IsObservationEnabled;
    public void Observe(ResolvedEnvironmentTarget target) => inner.Observe(target);
    public void Observe(ResolvedEnvironmentTarget target, EnvironmentResolutionContext context)
    {
        contexts.Capture(target, context);
        inner.Observe(target);
    }
}

internal sealed class CapturedProfileGeographyClient(
    HttpClient http, CapturedProfileClients contexts, MsalSilentTokenProvider selectedTokens,
    TelemetryRoutingDiagnostics? diagnostics = null) : IEnvironmentGeographyClient
{
    public Task<string?> GetGeographyAsync(ResolvedEnvironmentTarget target, CancellationToken cancellationToken)
    {
        var context = contexts.For(target);
        if (context is null)
        {
            diagnostics?.Write("lookup-skipped", "reason=captured-geography-context-unavailable");
            return Task.FromResult<string?>(null);
        }
        diagnostics?.Write("captured-geography-context-resolved");
        return new PowerPlatformApiEnvironmentGeographyClient(http, new CapturedSelectedTokens(selectedTokens, context.Profile, diagnostics),
            context.Target, new(), diagnostics: diagnostics).GetGeographyAsync(target, cancellationToken);
    }

    private sealed class CapturedSelectedTokens(MsalSilentTokenProvider tokens, AuthProfile profile,
        TelemetryRoutingDiagnostics? diagnostics) : ISelectedAccountTokenProvider
    {
        public Task<TokenAcquisitionResult?> TryAcquireTokenSilentAsync(string resource, string targetTenantId, CancellationToken cancellationToken) =>
            tokens.TryAcquireForProfileAsync(profile, resource, targetTenantId, cancellationToken, diagnostics);
    }
}

internal sealed class CapturedProfileTelemetryDestinationResolver(
    CapturedProfileClients contexts, IEnvironmentGeographyClient geography,
    PowerPlatformApiTargetConfig bootstrapTarget, bool targetKnown,
    CommandTelemetryTenantObserver? tenantObserver,
    TelemetryRoutingDiagnostics? diagnostics = null,
    FileTelemetryCollectorCache? collectorCache = null,
    EnvironmentSelectionService? environmentSelections = null) : ITelemetryDestinationResolver
{
    public bool ActivationAvailable => targetKnown && !contexts.HasSovereignContext &&
        new TelemetryDestinationResolver(contexts.Current?.Target ?? bootstrapTarget, geography).ActivationAvailable;

    public async ValueTask<TelemetryDestination?> ResolveAsync(TelemetryEnvironmentTarget target, CancellationToken cancellationToken)
    {
        try
        {
            if (!targetKnown)
            {
                diagnostics?.Write("routing-skipped", "reason=target-unclassified collector=none");
                return null;
            }
            var snapshot = target.ProfileSnapshot;
            if (snapshot is { IsKnown: false })
            {
                diagnostics?.Write("routing-skipped", "reason=profile-context-unknown collector=none");
                return null;
            }
            var profileTarget = snapshot?.Profile is { } selectedProfile
                ? PowerPlatformApiTargetSelection.TargetFor(selectedProfile.Cloud, selectedProfile.Ring) : null;
            if (profileTarget is { Cloud: not CloudInstance.Public } || contexts.HasSovereignContext)
            {
                diagnostics?.Write("routing-skipped", "reason=cloud-no-send collector=none");
                return null;
            }
            var captured = target.Environments.Select(contexts.For).ToArray();
            if (captured.Any(context => context is null))
            {
                diagnostics?.Write("routing-skipped", "reason=captured-context-unavailable-or-ambiguous collector=none");
                return null;
            }
            if (captured.Select(context => (context!.Profile.ProfileId, context.Profile.Revision, context.Target)).Distinct().Skip(1).Any())
            {
                diagnostics?.Write("routing-skipped", "reason=captured-context-conflict collector=none");
                return null;
            }
            if (snapshot is not null
                && captured.Any(context => !snapshot.MatchesProfile(context!.Profile) || context.Target != profileTarget))
            {
                diagnostics?.Write("routing-skipped", "reason=captured-profile-mismatch collector=none");
                return null;
            }
            var resourceTarget = captured.FirstOrDefault()?.Target ?? profileTarget
                ?? (snapshot is not null ? bootstrapTarget : contexts.Current?.Target ?? bootstrapTarget);
            if (!contexts.MatchesProductTarget(resourceTarget))
            {
                diagnostics?.Write("routing-skipped", "reason=product-target-mismatch collector=none");
                return null;
            }
            if (snapshot is not null && !contexts.MatchesActiveInventoryProfile(snapshot))
            {
                diagnostics?.Write("routing-skipped", "reason=captured-profile-mismatch collector=none");
                return null;
            }
            diagnostics?.Write("captured-context-resolved");
            ResolvedEnvironmentTarget? cachedProfileEnvironment = null;
            if (target.IsAbsent && collectorCache is not null
                && snapshot?.Profile is { } profile && environmentSelections is not null
                && resourceTarget.Cloud == CloudInstance.Public && resourceTarget.Ring == PowerPlatformApiRing.Production
                && new TelemetryDestinationResolver(resourceTarget, geography).ActivationAvailable)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var binding = await environmentSelections.GetActiveBindingAsync(profile, cancellationToken).ConfigureAwait(false);
                    if (binding is { IsBound: true, IsSignedIn: true })
                        cachedProfileEnvironment = new(binding.Environment.EnvironmentId, binding.Environment.TenantId);
                    diagnostics?.Write(cachedProfileEnvironment is null
                        ? "profile-environment-unavailable" : "profile-environment-resolved");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    diagnostics?.Write("profile-environment-failed");
                    OptionalMeasurementDiagnostics.Report(OptionalMeasurementFailureCategory.TelemetryDestinationResolution);
                }
            }
            return await new TelemetryDestinationResolver(resourceTarget, geography,
                TelemetryIngestionConfiguration.ProductionKey, TelemetryIngestionConfiguration.NonProductionKey, tenantObserver,
                diagnostics: diagnostics, collectorCache: collectorCache, cachedProfileEnvironment: cachedProfileEnvironment)
                .ResolveAsync(target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            diagnostics?.Complete();
        }
    }
}

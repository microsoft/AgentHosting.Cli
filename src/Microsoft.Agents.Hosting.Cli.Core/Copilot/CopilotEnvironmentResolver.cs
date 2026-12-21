using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Copilot;

/// <summary>
/// Resolves the environment coordinates a Copilot Studio command runs against, turning the selected or
/// explicitly supplied environment into the Dataverse organization the sync library needs.
/// </summary>
public sealed class CopilotEnvironmentResolver
{
    private readonly EnvironmentSelectionService _environments;
    private readonly PowerPlatformCloudMap _cloudMap;
    private readonly ICopilotEnvironmentIdentityPort? _identity;

    /// <summary>Creates a resolver over <paramref name="environments"/>.</summary>
    /// <param name="environments">The environment selection service.</param>
    /// <param name="cloudMap">Decides which Dataverse organizations this cloud serves.</param>
    /// <param name="identity">Verifies unverified organization coordinates before remote writes.</param>
    public CopilotEnvironmentResolver(EnvironmentSelectionService environments, PowerPlatformCloudMap cloudMap,
        ICopilotEnvironmentIdentityPort? identity = null)
    {
        _environments = environments ?? throw new ArgumentNullException(nameof(environments));
        _cloudMap = cloudMap ?? throw new ArgumentNullException(nameof(cloudMap));
        _identity = identity;
    }

    /// <summary>Verifies locally recorded coordinates once before writing to the captured organization.</summary>
    public async Task<CopilotEnvironmentContext> VerifyForWriteAsync(
        CopilotEnvironmentContext environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        cancellationToken.ThrowIfCancellationRequested();
        if (environment.DataverseIdentityVerified) return environment;
        var identity = _identity ?? throw new AuthenticationContextException(
            "No Dataverse organization-identity verifier is configured for the captured write target.");
        await identity.VerifyAsync(environment, cancellationToken).ConfigureAwait(false);
        return environment with { DataverseIdentityVerified = true };
    }

    /// <summary>Resolves the environment context for one command.</summary>
    /// <param name="environmentId">An explicit environment id, or <see langword="null"/> for the active selection.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>The resolved environment context.</returns>
    public async Task<CopilotEnvironmentContext> ResolveAsync(string? environmentId, CancellationToken cancellationToken) =>
        await ResolveAsync(environmentId, [], cancellationToken).ConfigureAwait(false);

    /// <summary>Resolves identity coordinates for local registration without requiring Dataverse.</summary>
    public Task<PowerPlatformEnvironment> ResolveIdentityAsync(
        string? environmentId, IReadOnlyList<EnvironmentCoordinates> coordinates, CancellationToken cancellationToken) =>
        _environments.ResolveForCommandAsync(environmentId, coordinates, cancellationToken);

    /// <summary>Resolves using existing coordinates belonging to the selected target.</summary>
    public async Task<CopilotEnvironmentContext> ResolveAsync(
        string? environmentId, IReadOnlyList<EnvironmentCoordinates> coordinates, CancellationToken cancellationToken,
        bool requireUser = false) =>
        await RequireDataverseAsync(await _environments.ResolveForCommandAsync(environmentId, coordinates, cancellationToken, requireUser).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);

    /// <summary>Resolves the environment context for a command that calls the Copilot Studio agent-management gateway, reading the inventory when resolution did not carry the gateway.</summary>
    public async Task<CopilotEnvironmentContext> ResolveWithAgentManagementGatewayAsync(string? environmentId, CancellationToken cancellationToken) =>
        await RequireDataverseAsync(await _environments.ResolveForCommandAsync(environmentId, [], cancellationToken, requireUser: true).ConfigureAwait(false),
            cancellationToken, requireGateway: true).ConfigureAwait(false);

    /// <summary>Resolves an additional target without reading another active profile.</summary>
    public async Task<CopilotEnvironmentContext> ResolveForContextAsync(
        EnvironmentResolutionContext context, string environmentId, CancellationToken cancellationToken) =>
        await RequireDataverseAsync(await _environments.ResolveForProfileAsync(context.Profile, environmentId, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);

    /// <summary>Resolves an additional target using matching local coordinates and the already captured profile.</summary>
    public async Task<CopilotEnvironmentContext> ResolveForContextAsync(
        EnvironmentResolutionContext context, string environmentId, IReadOnlyList<EnvironmentCoordinates> coordinates,
        CancellationToken cancellationToken) =>
        await RequireDataverseAsync(await _environments.ResolveForContextAsync(context, environmentId, coordinates, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);

    /// <summary>Resolves the explicit or the active environment from the environment inventory, so its Dataverse organization is current.</summary>
    /// <param name="environmentId">An explicit environment id, or <see langword="null"/> for the active selection.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>The resolved environment context.</returns>
    public async Task<CopilotEnvironmentContext> ResolveFromInventoryAsync(string? environmentId, CancellationToken cancellationToken)
    {
        return ToContext(await _environments.DiscoverForCommandAsync(environmentId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Every environment the operator can reach, resolved from one listing.
    /// </summary>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The inventory, ordered by environment id.</returns>
    public async Task<CopilotEnvironmentInventory> ListAsync(CancellationToken cancellationToken)
    {
        var resolved = (await _environments.ListAvailableAsync(cancellationToken).ConfigureAwait(false))
            .OrderBy(environment => environment.EnvironmentId, StringComparer.Ordinal)
            .Select(environment => (environment.EnvironmentId, Context: TryToContext(environment)))
            .ToArray();

        return new CopilotEnvironmentInventory
        {
            Reachable = [.. resolved.Select(entry => entry.Context).OfType<CopilotEnvironmentContext>()],
            Unreachable = [.. resolved.Where(entry => entry.Context is null).Select(entry => entry.EnvironmentId)],
        };
    }

    private async Task<CopilotEnvironmentContext> RequireDataverseAsync(
        PowerPlatformEnvironment environment, CancellationToken cancellationToken, bool requireGateway = false)
    {
        if ((environment.InstanceUrl is null || requireGateway && environment.AgentManagementUrl is null) && !environment.DataverseIdentityVerified
            && environment.Context?.Profile.PrincipalType == AuthPrincipalType.User)
            environment = await _environments.RefreshForProfileAsync(
                environment.Context.Profile, environment.EnvironmentId, cancellationToken).ConfigureAwait(false);
        var context = ToContext(environment);
        return requireGateway && context.AgentManagementUrl is null ? throw CopilotStudioException.AgentManagementEndpointMissing(context.EnvironmentId) : context;
    }

    private CopilotEnvironmentContext ToContext(PowerPlatformEnvironment environment)
    {
        if (TryToContext(environment) is { } context)
        {
            return context;
        }

        throw Uri.TryCreate(environment.InstanceUrl, UriKind.Absolute, out var untrusted)
            ? Map(environment).UntrustedDataverseOrganization(untrusted, environment.EnvironmentId)
            : CopilotStudioException.EnvironmentMissingInstanceUrl(environment.EnvironmentId);
    }

    private CopilotEnvironmentContext? TryToContext(PowerPlatformEnvironment environment) =>
        Uri.TryCreate(environment.InstanceUrl, UriKind.Absolute, out var dataverseOrganization)
        && Map(environment).IsTrustedDataverseOrganization(dataverseOrganization)
            ? new CopilotEnvironmentContext
            {
                EnvironmentId = environment.EnvironmentId,
                DataverseIdentityVerified = environment.DataverseIdentityVerified,
                Context = environment.Context,
                TenantId = environment.TenantId,
                DataverseOrganization = dataverseOrganization,
                AgentManagementUrl = Uri.TryCreate(environment.AgentManagementUrl, UriKind.Absolute, out var agentManagement) ? agentManagement : null,
            }
            : null;

    private PowerPlatformCloudMap Map(PowerPlatformEnvironment environment) =>
        environment.Context is { } captured ? PowerPlatformCloudMap.ForTarget(captured.Target) : _cloudMap;
}

/// <summary>The environments a tenant-wide command can and cannot reach.</summary>
public sealed record CopilotEnvironmentInventory
{
    /// <summary>Environments carrying a usable Dataverse organization url.</summary>
    public required IReadOnlyList<CopilotEnvironmentContext> Reachable { get; init; }

    /// <summary>Environments skipped because they carry no usable Dataverse organization url.</summary>
    public required IReadOnlyList<string> Unreachable { get; init; }
}

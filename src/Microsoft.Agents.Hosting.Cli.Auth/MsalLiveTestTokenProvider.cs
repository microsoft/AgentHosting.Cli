using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Auth;

/// <summary>
/// Acquires the user or application token used by the live-test integration.
///
/// This adapter deliberately uses the configured AgentHost public client and delegates the
/// silent-first acquisition to <see cref="Microsoft.Agents.Hosting.Cli.Core.Ports.ITokenProvider"/> and user consent fallback to
/// <see cref="Microsoft.Agents.Hosting.Cli.Auth.MsalConsentTokenAcquisition"/>.
/// </summary>
public sealed class MsalLiveTestTokenProvider : ITokenProvider
{
    /// <summary>The delegated permission required to invoke Copilot Studio agents.</summary>
    public const string CopilotStudioInvokeScope = "https://api.powerplatform.com/CopilotStudio.Copilots.Invoke";

    private readonly ITokenProvider _silentTokenProvider;
    private readonly ILiveTestConsentTokenAcquisition _acquisition;
    private readonly AgentHostClientAppConfiguration _client;
    private readonly IAuthProfileStore? _profiles;
    private readonly AuthProfile? _profile;

    /// <summary>The captured principal mode; legacy delegated callers use user mode.</summary>
    public AuthPrincipalType PrincipalType => _profile?.PrincipalType ?? AuthPrincipalType.User;

    /// <summary>
    /// Creates an adapter backed by the CLI's silent token provider and shared MSAL consent acquisition.
    /// </summary>
    public MsalLiveTestTokenProvider(
        ITokenProvider silentTokenProvider,
        MsalConsentTokenAcquisition acquisition,
        AgentHostAuthOptions options,
        IPlatformInfo platform,
        IAuthProfileStore? profiles = null)
        : this(
            silentTokenProvider,
            new SharedConsentTokenAcquisition(acquisition),
            options,
            platform,
            profiles)
    {
    }

    internal MsalLiveTestTokenProvider(
        ITokenProvider silentTokenProvider,
        ILiveTestConsentTokenAcquisition acquisition,
        AgentHostAuthOptions options,
        IPlatformInfo platform,
        IAuthProfileStore? profiles = null)
    {
        _silentTokenProvider = silentTokenProvider ?? throw new ArgumentNullException(nameof(silentTokenProvider));
        _acquisition = acquisition ?? throw new ArgumentNullException(nameof(acquisition));
        ArgumentNullException.ThrowIfNull(options);
        _client = AgentHostClientAppConfiguration.Create(options.ClientId, platform);
        _profiles = profiles;
    }

    private MsalLiveTestTokenProvider(MsalLiveTestTokenProvider source, AuthProfile profile, ITokenProvider silent)
    {
        _silentTokenProvider = silent;
        _acquisition = source._acquisition;
        _client = source._client;
        _profiles = source._profiles;
        _profile = profile;
    }

    /// <summary>Captures one profile for both preflight consent and subsequent SDK callbacks.</summary>
    public async Task<MsalLiveTestTokenProvider> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_profile is not null) return this;
        var profiles = _profiles ?? throw new AuthProfileStateException("Live testing requires a profile store.");
        var profile = await profiles.GetActiveProfileAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new NotSignedInException("No active authentication profile is available for live testing.");
        if (profile.Cloud != CloudInstance.Public || profile.Ring != PowerPlatformApiRing.Production)
            throw new UsageException("Live testing supports only public-cloud production authentication profiles.");
        var silent = _silentTokenProvider as MsalSilentTokenProvider
            ?? throw new AuthProfileStateException("Live testing requires a profile-bound silent token adapter.");
        return new(this, profile, silent.ForProfile(profile));
    }

    /// <summary>Acquires a token using the captured principal mode, without interactive application fallback.</summary>
    public Task<string> AcquireTokenAsync(string targetTenantId, bool nonInteractive, CancellationToken cancellationToken) =>
        AcquireAsync(targetTenantId, nonInteractive, PrincipalType == AuthPrincipalType.ServicePrincipal
            ? "https://api.powerplatform.com/.default" : CopilotStudioInvokeScope, cancellationToken);

    Task<TokenAcquisitionResult> ITokenProvider.AcquireTokenSilentAsync(string resource, string? targetTenantId, CancellationToken cancellationToken) =>
        _silentTokenProvider.AcquireTokenSilentAsync(resource, targetTenantId, cancellationToken);

    Task<TokenAcquisitionResult> ITokenProvider.AcquireTokenSilentAsync(IReadOnlyList<string> scopes, string? targetTenantId, CancellationToken cancellationToken) =>
        _silentTokenProvider.AcquireTokenSilentAsync(scopes, targetTenantId, cancellationToken);

    /// <summary>
    /// Acquires the delegated Power Platform bearer token for the resolved destination tenant.
    /// The selected active account is used by the CLI's silent provider. When
    /// <paramref name="nonInteractive"/> is <see langword="true"/>, required interaction is surfaced
    /// without opening UI; otherwise consent acquisition may fall back to the configured interactive flow.
    /// </summary>
    public Task<string> AcquireDelegatedTokenAsync(
        string targetTenantId,
        bool nonInteractive,
        CancellationToken cancellationToken) =>
        AcquireAsync(targetTenantId, nonInteractive, CopilotStudioInvokeScope, cancellationToken);

    private async Task<string> AcquireAsync(
        string targetTenantId, bool nonInteractive, string scope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetTenantId))
        {
            throw new ArgumentException(
                "A resolved destination tenant is required for live-test token acquisition.",
                nameof(targetTenantId));
        }

        TokenAcquisitionResult result;
        try
        {
            result = await _silentTokenProvider
                .AcquireTokenSilentAsync([scope], targetTenantId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InteractionRequiredException) when (nonInteractive && PrincipalType == AuthPrincipalType.User)
        {
            throw new InteractionRequiredException(
                "Copilot Studio delegated consent is required, but interaction is disabled (--non-interactive).",
                remediation: "Rerun interactively so you can sign in or consent to Copilot Studio.",
                resource: InteractionRequiredResource.Unspecified);
        }
        catch (Exception failure) when (PrincipalType == AuthPrincipalType.User && !nonInteractive
            && failure is InteractionRequiredException or BrokerUnavailableException)
        {
            result = await _acquisition
                .AcquireAsync(
                    nonInteractive: false,
                    _client.ClientId,
                    _client.RedirectUri.OriginalString,
                    [CopilotStudioInvokeScope],
                    targetTenantId,
                    interactionMessage:
                        "Copilot Studio delegated consent is required, but interaction is disabled (--non-interactive).",
                    interactionRemediation:
                        "Rerun interactively so you can sign in or consent to Copilot Studio, then retry.",
                    interactionResource: InteractionRequiredResource.Unspecified,
                    cancellationToken,
                    _profile)
                .ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(result.AccessToken))
            throw new TokenClaimException("The live-test token provider returned an empty token.", TokenClaimFailure.Malformed);
        if (string.IsNullOrWhiteSpace(result.TenantId))
        {
            throw new TokenClaimException(
                "The access token did not report the tenant required by the live-test destination.",
                TokenClaimFailure.WrongTenant,
                remediation: $"Run `msagent auth create --tenant {targetTenantId}` for the intended cloud with an account in that tenant.");
        }

        return AcquiredTokenTenant.Require(result, targetTenantId);
    }

    internal interface ILiveTestConsentTokenAcquisition
    {
        Task<TokenAcquisitionResult> AcquireAsync(
            bool nonInteractive,
            Guid clientId,
            string redirectUri,
            IReadOnlyList<string> scopes,
            string? targetTenantId,
            string interactionMessage,
            string interactionRemediation,
            InteractionRequiredResource interactionResource,
            CancellationToken cancellationToken,
            AuthProfile? capturedProfile = null);
    }

    private sealed class SharedConsentTokenAcquisition(
        MsalConsentTokenAcquisition acquisition) : ILiveTestConsentTokenAcquisition
    {
        private readonly MsalConsentTokenAcquisition _acquisition =
            acquisition ?? throw new ArgumentNullException(nameof(acquisition));

        public Task<TokenAcquisitionResult> AcquireAsync(
            bool nonInteractive,
            Guid clientId,
            string redirectUri,
            IReadOnlyList<string> scopes,
            string? targetTenantId,
            string interactionMessage,
            string interactionRemediation,
            InteractionRequiredResource interactionResource,
            CancellationToken cancellationToken,
            AuthProfile? capturedProfile = null) =>
            _acquisition.AcquireAsync(
                clientId,
                redirectUri,
                scopes,
                targetTenantId,
                interactionMessage,
                interactionRemediation,
                interactionResource,
                cancellationToken,
                trySilentFirst: false,
                capturedProfile: capturedProfile);
    }
}

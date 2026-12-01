using Microsoft.Agents.Hosting.Cli.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Operations;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Tests;

public sealed class WorkflowValidationTokenProviderTests
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private static AuthProfile Profile() => new()
    {
        ProfileId = "captured",
        AccountKey = "selected-account",
        HomeAccountId = "selected-account",
        Username = "selected@example.com",
        TenantId = Tenant,
        ClientId = PowerPlatformApiPermissions.AgentHostCliApplicationId,
        CredentialMethod = AuthCredentialMethod.DeviceCode,
        CredentialReference = AuthCredentialReference.OwnedV1Prefix + "selected-cache",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsesTheSuccessfulContractWithoutChangingTheCapturedProfile(bool allowInteraction)
    {
        var credentials = new Credentials();
        var profile = Profile();

        var token = await new MsalWorkflowValidationTokenProvider(credentials)
            .AcquireAsync(profile, Tenant, allowInteraction, default);

        Assert.Same(profile, credentials.Profile);
        Assert.Equal("04b07795-8ddb-461a-bbee-02f9e1bf7b46", credentials.Client.ToString("D"));
        Assert.Equal(["https://service.powerapps.com/.default"], credentials.Scopes);
        Assert.Equal(Tenant, credentials.TenantId);
        Assert.Equal(allowInteraction, credentials.AllowInteraction);
        Assert.Equal(!allowInteraction, credentials.TrySilentFirst);
        Assert.Equal(PowerPlatformApiPermissions.AgentHostCliApplicationId, profile.ClientId);
        Assert.Equal(credentials.Token, token.AccessToken);
    }

    [Theory]
    [InlineData("aud", "https://api.bap.microsoft.com")]
    [InlineData("appid", "21fadfba-178a-47f0-8ce6-07c05eb346ca")]
    [InlineData("tid", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    [InlineData("idtyp", "app")]
    public async Task WrongValidationIdentityFailsClosed(string claim, string value)
    {
        var credentials = new Credentials();
        credentials.Claims[claim] = value;

        var failure = await Assert.ThrowsAsync<TokenClaimException>(() =>
            new MsalWorkflowValidationTokenProvider(credentials).AcquireAsync(Profile(), Tenant, false, default));
        Assert.Equal(WorkflowValidationAuthentication.SignInRemediation, failure.Remediation);
    }

    [Fact]
    public async Task MissingConsentRequiresExplicitSetupRatherThanFallback()
    {
        var credentials = new Credentials { Failure = new InteractionRequiredException("not cached") };

        var failure = await Assert.ThrowsAsync<InteractionRequiredException>(() =>
            new MsalWorkflowValidationTokenProvider(credentials).AcquireAsync(Profile(), Tenant, false, default));

        Assert.Contains("workflow validation", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(credentials.AllowInteraction);
    }

    [Fact]
    public async Task LegacyProfileRequiresExplicitPrivateCacheSetupBeforeAcquisition()
    {
        var credentials = new Credentials();

        await Assert.ThrowsAsync<InteractionRequiredException>(() =>
            new MsalWorkflowValidationTokenProvider(credentials).AcquireAsync(
                Profile() with { CredentialReference = null }, Tenant, false, default));

        Assert.Null(credentials.Profile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedOwnedCacheConsentRemainsBoundToTheSameUser(bool wrongUser)
    {
        using var h = new ProfileCredentialTests.Harness();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var profile = await h.Provider.AuthenticateAsync(
            new AuthCreateRequest { DeviceCode = true, Tenant = ProfileCredentialTests.Tenant }, cancellation.Token);
        try
        {
            var credentials = new Credentials();
            credentials.Claims["tid"] = ProfileCredentialTests.Tenant;
            h.Acquisition.Next = new()
            {
                AccessToken = ProfileCredentialTests.Jwt(credentials.Claims),
                HomeAccountId = wrongUser ? "another-user.home" : profile.HomeAccountId,
                TenantId = ProfileCredentialTests.Tenant,
            };
            var provider = new MsalWorkflowValidationTokenProvider(h.Provider);
            if (wrongUser)
            {
                var failure = await Assert.ThrowsAsync<AuthenticationException>(() =>
                    provider.AcquireAsync(profile, ProfileCredentialTests.Tenant, true, cancellation.Token));
                Assert.Equal(ErrorCodes.Authentication.ActiveAccountMismatch, failure.ErrorCode);
            }
            else
            {
                await provider.AcquireAsync(profile, ProfileCredentialTests.Tenant, true, cancellation.Token);
                h.Profiles.Items.Add(profile);
                await h.Provider.CompleteCreationAsync(profile, cancellation.Token);
                await provider.AcquireAsync(profile, ProfileCredentialTests.Tenant, false, cancellation.Token);
                Assert.False(h.Acquisition.Requests.Last().InteractionAllowed);
                Assert.False(h.Acquisition.Requests.Last().ForceInteractive);
            }
            Assert.All(h.Acquisition.Requests,
                request => Assert.Equal(profile.CredentialReference, request.CacheReference));
            Assert.Equal(profile.HomeAccountId, h.Acquisition.Requests.Last().HomeAccountId);
        }
        finally
        {
            h.Profiles.Items.Clear();
            await h.Provider.RemoveOwnedCredentialAsync(profile, default);
        }
    }

    private sealed class Credentials : IProfileConsentTokenAcquisition
    {
        internal AuthProfile? Profile;
        internal Guid Client;
        internal IReadOnlyList<string>? Scopes;
        internal string? TenantId;
        internal bool AllowInteraction;
        internal bool TrySilentFirst;
        internal Exception? Failure;
        internal string? Token;
        internal Dictionary<string, object> Claims { get; } = new()
        {
            ["aud"] = "https://service.powerapps.com",
            ["appid"] = "04b07795-8ddb-461a-bbee-02f9e1bf7b46",
            ["tid"] = Tenant,
            ["oid"] = "ffffffff-ffff-ffff-ffff-ffffffffffff",
            ["scp"] = "user_impersonation",
            ["idtyp"] = "user",
        };

        public Task<TokenAcquisitionResult> AcquireConsentAsync(AuthProfile profile, Guid clientId,
            string redirectUri, IReadOnlyList<string> scopes, string? targetTenantId, CancellationToken ct,
            bool trySilentFirst = true, bool allowInteraction = true)
        {
            Profile = profile;
            Client = clientId;
            Scopes = scopes;
            TenantId = targetTenantId;
            AllowInteraction = allowInteraction;
            TrySilentFirst = trySilentFirst;
            if (Failure is not null) return Task.FromException<TokenAcquisitionResult>(Failure);
            Token = ProfileCredentialTests.Jwt(Claims);
            return Task.FromResult(new TokenAcquisitionResult { AccessToken = Token, TenantId = targetTenantId });
        }
    }
}

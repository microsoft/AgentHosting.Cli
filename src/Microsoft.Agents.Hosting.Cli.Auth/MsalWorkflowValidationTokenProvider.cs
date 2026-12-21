using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Auth;

/// <summary>Uses the captured profile's private cache with the validation-specific public client.</summary>
public sealed class MsalWorkflowValidationTokenProvider(
    IProfileConsentTokenAcquisition credentials) : IWorkflowValidationTokenProvider
{
    public async Task<TokenAcquisitionResult> AcquireAsync(AuthProfile profile, string tenantId,
        bool allowInteraction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        if (profile.Cloud != CloudInstance.Public)
            throw WorkflowValidationException.Unavailable("FlowRP workflow validation is supported only in the public cloud.");
        if (profile.PrincipalType != AuthPrincipalType.User
            || profile.CredentialMethod is not (AuthCredentialMethod.Broker or AuthCredentialMethod.Browser or AuthCredentialMethod.DeviceCode))
            throw new UserPrincipalRequiredException();
        if (profile.CredentialReference?.StartsWith(AuthCredentialReference.OwnedV1Prefix, StringComparison.Ordinal) != true)
            throw SignInRequired();
        try
        {
            var token = await credentials.AcquireConsentAsync(profile,
                Guid.Parse(WorkflowValidationAuthentication.ClientId), "http://localhost",
                [WorkflowValidationAuthentication.Scope], tenantId, cancellationToken,
                trySilentFirst: !allowInteraction, allowInteraction: allowInteraction).ConfigureAwait(false);
            var accessToken = AcquiredTokenTenant.Require(token, tenantId);
            new PpapiTokenClaimsValidator(WorkflowValidationAuthentication.ClientId).ValidateForProfile(
                accessToken, WorkflowValidationAuthentication.Audience, tenantId, profile, []);
            return token;
        }
        catch (InteractionRequiredException)
        {
            throw SignInRequired();
        }
        catch (TokenClaimException failure)
        {
            throw new TokenClaimException(
                "Workflow validation credentials do not match the required validation identity.",
                failure.Failure, WorkflowValidationAuthentication.SignInRemediation);
        }
    }

    private static InteractionRequiredException SignInRequired() =>
        new("Workflow validation requires a validation-specific user sign-in.",
            remediation: WorkflowValidationAuthentication.SignInRemediation);
}

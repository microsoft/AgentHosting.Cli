using Microsoft.Agents.Hosting.Cli.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Telemetry;

internal sealed record CommandTelemetryProfileSnapshot
{
    private readonly AuthSessionContext? _sessionContext;

    private CommandTelemetryProfileSnapshot(AuthProfile? profile, AuthSessionContext? sessionContext, bool isKnown)
    {
        Profile = profile;
        _sessionContext = sessionContext;
        IsKnown = isKnown;
    }

    internal AuthProfile? Profile { get; }
    internal bool IsKnown { get; }
    internal CommandTelemetryProfileContext? Context =>
        CommandTelemetryProfileContext.FromProfile(Profile, _sessionContext);

    internal bool MatchesProfile(AuthProfile profile) =>
        IsKnown && Profile is { } selected
        && selected.ProfileId == profile.ProfileId
        && selected.AccountKey == profile.AccountKey
        && string.Equals(selected.TenantId, profile.TenantId, StringComparison.OrdinalIgnoreCase)
        && selected.Cloud == profile.Cloud && selected.Ring == profile.Ring;

    internal static CommandTelemetryProfileSnapshot Unknown { get; } = new(null, null, false);

    internal static CommandTelemetryProfileSnapshot FromProfile(
        AuthProfile? profile, AuthSessionContext? sessionContext = null) =>
        new(profile, sessionContext, true);
}

internal readonly record struct CommandTelemetryProfileContext(
    string AccountKey,
    Guid TenantId,
    Guid? PrincipalObjectId)
{
    internal static CommandTelemetryProfileContext? FromProfile(
        AuthProfile? profile,
        AuthSessionContext? sessionContext = null) =>
        FromContext(AuthProfileTelemetryContext.FromProfile(profile), sessionContext);

    internal static CommandTelemetryProfileContext? FromContext(
        AuthProfileTelemetryContext? context,
        AuthSessionContext? sessionContext = null)
    {
        if (context is not { } selected)
        {
            return null;
        }

        bool matchesSession = sessionContext is null
            || SameOptional(selected.ClientId, sessionContext.ClientId)
                && SameOptional(selected.Authority, sessionContext.Authority)
                && selected.Cloud == sessionContext.Cloud;
        return new(selected.AccountKey, selected.TenantId, matchesSession ? selected.PrincipalObjectId : null);
    }

    private static bool SameOptional(string? left, string? right) =>
        string.Equals(
            string.IsNullOrWhiteSpace(left) ? null : left,
            string.IsNullOrWhiteSpace(right) ? null : right,
            StringComparison.OrdinalIgnoreCase);
}

internal interface ICommandTelemetryProfileContextSource
{
    ValueTask<CommandTelemetryProfileContext?> GetSelectedAsync(
        CancellationToken cancellationToken);
}

internal sealed class CommandTelemetryProfileContextSource(
    IAuthProfileTelemetryStore profileStore,
    AuthSessionContext sessionContext) :
    ICommandTelemetryProfileContextSource
{
    private readonly IAuthProfileTelemetryStore _profileStore =
        profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    private readonly AuthSessionContext _sessionContext =
        sessionContext ?? throw new ArgumentNullException(nameof(sessionContext));

    public async ValueTask<CommandTelemetryProfileContext?> GetSelectedAsync(
        CancellationToken cancellationToken)
    {
        AuthProfileTelemetryContext? context =
            await _profileStore
                .GetActiveTelemetryContextAsync(cancellationToken)
                .ConfigureAwait(false);
        return CommandTelemetryProfileContext.FromContext(context, _sessionContext);
    }
}

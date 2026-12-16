using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Auth;

/// <summary>Builds the guidance printed when broker sign-in fails and sign-in continues with a device code.</summary>
public static class BrokerFallbackNotice
{
    /// <summary>Names the broker's failure <paramref name="reason"/>, MSAL's error code and identifiers, so it can be reported.</summary>
    public static string Create(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        return $"Broker sign-in failed ({reason}), so msagent will use a device code.";
    }

    /// <summary>Names the broker failure and explains platform-specific prerequisites without diagnosing the cause.</summary>
    public static string Create(string reason, IPlatformInfo platform)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(platform);

        return platform.IsMacOs
            ? string.Join(Environment.NewLine + Environment.NewLine,
                $"Broker sign-in could not complete ({reason}).",
                "Broker-based sign-in on macOS requires a configured Microsoft Enterprise SSO plug-in, provided by Company Portal.",
                "Continuing with device-code sign-in. Your organization's policies must permit this method. If it is blocked, contact your device or identity administrator to resolve broker sign-in.")
            : Create(reason);
    }
}

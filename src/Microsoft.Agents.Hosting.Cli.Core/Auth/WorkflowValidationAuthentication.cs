namespace Microsoft.Agents.Hosting.Cli.Core.Auth;

/// <summary>The public-cloud authentication contract for FlowRP workflow validation.</summary>
public static class WorkflowValidationAuthentication
{
    public const string ClientId = "21fadfba-178a-47f0-8ce6-07c05eb346ca";
    public const string Audience = "https://service.powerapps.com";
    public const string Scope = "https://service.powerapps.com/.default";
    public const string SignInRemediation =
        "Run `msagent auth create --workflowValidation` for the intended account, tenant and cloud, then retry deployment.";
}

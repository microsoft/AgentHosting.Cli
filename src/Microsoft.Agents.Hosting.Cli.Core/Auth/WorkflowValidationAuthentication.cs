namespace Microsoft.Agents.Hosting.Cli.Core.Auth;

/// <summary>The public-cloud authentication contract verified against the FlowRP checker.</summary>
public static class WorkflowValidationAuthentication
{
    public const string ClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";
    public const string Audience = "https://service.powerapps.com";
    public const string Scope = "https://service.powerapps.com/.default";
    public const string SignInRemediation =
        "Run `msagent auth create --workflowValidation` for the intended account, tenant and cloud, then retry deployment.";
}

namespace Microsoft.Agents.Hosting.Cli.Core.Errors;

/// <summary>A standalone workflow could not pass mandatory pre-deployment validation.</summary>
public sealed class WorkflowValidationException : AgentHostingException
{
    private WorkflowValidationException(string message, int exitCode, string kind, string remediation, int code)
        : base(message, exitCode, kind, remediation, errorCode: code)
    {
    }

    /// <summary>The local workflow or its backend definition findings require correction.</summary>
    public static WorkflowValidationException Rejected(string reason) => new(
        $"Workflow validation failed before upload. {reason}",
        ExitCodes.Usage,
        "workflow-validation-failed",
        "Correct the workflow or its target connection bindings and deploy again. No workflow was uploaded, activated, or recorded as deployed.",
        ErrorCodes.Deployment.WorkflowValidationFailed);

    /// <summary>No authoritative, read-only validation verdict was available.</summary>
    public static WorkflowValidationException Unavailable(string reason) => new(
        $"Workflow validation could not be completed before upload. {reason}",
        ExitCodes.Failure,
        "workflow-validation-unavailable",
        "Check the selected profile, target environment, PowerApps service access, and flow checker availability, then retry. Validation cannot be bypassed with --overwrite or by omitting --publish.",
        ErrorCodes.Deployment.WorkflowValidationUnavailable);
}

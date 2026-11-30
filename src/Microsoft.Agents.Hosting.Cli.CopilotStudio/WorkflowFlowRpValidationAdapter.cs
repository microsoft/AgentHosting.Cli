using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Environments;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Http;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.Hosting.Cli.Core.Rendering;
using Microsoft.CopilotStudio.Sync;

namespace Microsoft.Agents.Hosting.Cli.CopilotStudio;

/// <summary>Checks the intended executable definition with FlowRP before a standalone upload.</summary>
public sealed class WorkflowFlowRpValidationAdapter(
    IWorkflowStorePort workflows,
    IWorkflowWorkspacePort workspaces,
    IProfileCredentialProvider? profileCredentials = null,
    Func<HttpMessageHandler>? createHandler = null) : IWorkflowValidationPort
{
    internal const string GraphCompilationWarning =
        "FlowRP accepted the supplied executable definition, but Studio designer-graph recompilation was not verified. The saved graph can compile differently and exceed Studio's nesting limit.";

    /// <inheritdoc />
    public async Task<WorkflowValidationOutcome> ValidateAsync(
        CopilotEnvironmentContext environment, string workspaceRoot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        cancellationToken.ThrowIfCancellationRequested();

        var context = environment.Context
            ?? throw WorkflowValidationException.Unavailable("A captured authentication profile is required.");
        if (context.Profile.PrincipalType != AuthPrincipalType.User)
            throw new UserPrincipalRequiredException();
        PowerAppsServiceTarget.RequireContext(context);
        _ = Endpoint(environment.EnvironmentId, context.Target, "new");
        if (profileCredentials is null)
            throw WorkflowValidationException.Unavailable("The host has no profile-bound service credential provider.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var audience = PowerAppsServiceTarget.AudienceFor(context);
            var token = await profileCredentials.AcquireAsync(context.Profile,
                [PacResourceScopeNormalizer.ForProfile(context.Profile).ToDefaultScope(audience)],
                environment.TenantId, deadline.Token).ConfigureAwait(false);
            var accessToken = AcquiredTokenTenant.Require(token, environment.TenantId);
            var claims = new PpapiTokenClaimsValidator().ValidateForProfile(
                accessToken, audience, environment.TenantId, context.Profile, []);
            if (environment.ResourcePrincipal is { } principal
                && (principal.Context != context
                    || !string.Equals(principal.TenantId, environment.TenantId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(principal.ObjectId, claims.ObjectId, StringComparison.OrdinalIgnoreCase)))
                throw new AuthenticationContextException("Workflow validation returned credentials for a different captured principal or tenant.");

            var input = await ReadInputAsync(workspaceRoot, deadline.Token).ConfigureAwait(false);
            var existing = await workflows.GetAsync(environment, input.WorkflowId, deadline.Token).ConfigureAwait(false);
            var endpoint = Endpoint(environment.EnvironmentId, context.Target,
                existing is null ? "new" : input.WorkflowId.ToString("D"));
            using var http = new HttpClient(createHandler?.Invoke() ?? TransportDefaults.CreateRedirectRejectingHandler())
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Content = new StringContent(new JsonObject
            {
                ["properties"] = new JsonObject { ["definition"] = JsonNode.Parse(input.Definition.GetRawText()) },
            }.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw WorkflowValidationException.Unavailable($"The target flow checker returned HTTP {(int)response.StatusCode}. No validation verdict was received.");

            await response.Content.LoadIntoBufferAsync(1024 * 1024, deadline.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
            var errors = Findings(document.RootElement, "errors");
            var warnings = Findings(document.RootElement, "warnings");
            if (errors.Count > 0)
                throw WorkflowValidationException.Rejected(string.Join(Environment.NewLine, errors));

            await input.RequireUnchangedAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return new WorkflowValidationOutcome
            {
                Warnings = input.HasDesignerGraph ? [.. warnings, GraphCompilationWarning] : warnings,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw WorkflowValidationException.Unavailable("The validation request timed out.");
        }
        catch (HttpRequestException)
        {
            throw WorkflowValidationException.Unavailable("The target flow checker request failed. No validation verdict was received.");
        }
        catch (JsonException)
        {
            throw WorkflowValidationException.Unavailable("The target flow checker returned an unreadable validation response.");
        }
    }

    private async Task<ValidationInput> ReadInputAsync(string workspaceRoot, CancellationToken cancellationToken)
    {
        var folder = workspaces.RequireSingle(workspaceRoot);
        string source;
        string metadata;
        try
        {
            source = await File.ReadAllTextAsync(Path.Combine(folder.FolderPath, WorkflowWorkspace.DefinitionFileName), cancellationToken).ConfigureAwait(false);
            metadata = await File.ReadAllTextAsync(Path.Combine(folder.FolderPath, WorkflowWorkspace.MetadataFileName), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw WorkflowValidationException.Rejected("The local workflow definition could not be read.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(WorkflowDefinitionFile.Read(source).Portable);
        }
        catch (JsonException)
        {
            throw WorkflowValidationException.Rejected("The local workflow definition is not valid JSON.");
        }

        using (document)
        {
            var definition = Property(Property(document.RootElement, "properties"), "definition");
            if (definition.ValueKind != JsonValueKind.Object)
                throw WorkflowValidationException.Rejected("workflow.json must contain an object at properties.definition.");
            var local = await workflows.ReadLocalAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
            if (local.WorkflowId != folder.WorkflowId)
                throw WorkflowValidationException.Rejected("The local workflow metadata and folder identify different workflows.");
            var triggers = Property(definition, "triggers");
            var hasGraph = triggers.ValueKind == JsonValueKind.Object && triggers.EnumerateObject().Any(trigger =>
            {
                var associated = Property(Property(trigger.Value, "metadata"), "associatedData");
                return Property(associated, "graph").ValueKind != JsonValueKind.Undefined
                    || Property(associated, "nodeActionMapping").ValueKind != JsonValueKind.Undefined;
            });
            return new(local.WorkflowId, definition.Clone(), hasGraph, folder.FolderPath, source, metadata);
        }
    }

    internal static Uri Endpoint(string environmentId, PowerPlatformApiTargetConfig configuration, string flowId)
    {
        var target = PowerPlatformApiTargetSelection.Require(configuration);
        if (target.Cloud != CloudInstance.Public)
            throw WorkflowValidationException.Unavailable("FlowRP workflow validation is supported only in the public cloud.");
        var guidText = environmentId.StartsWith("Default-", StringComparison.OrdinalIgnoreCase) ? environmentId[8..] : environmentId;
        if (!Guid.TryParseExact(guidText, "D", out var environmentGuid) || environmentGuid == Guid.Empty)
            throw WorkflowValidationException.Unavailable("The deployment must name a complete environment GUID.");
        if (flowId != "new" && (!Guid.TryParseExact(flowId, "D", out var workflowGuid) || workflowGuid == Guid.Empty))
            throw WorkflowValidationException.Unavailable("The validation target must be a workflow GUID or the unsaved-flow identifier.");

        return new Uri(PowerPlatformApiDiscovery.GetEnvironmentEndpoint(target, environmentId),
            $"/powerautomate/flows/{flowId}/checkFlowAlerts?agentValidations=true&api-version=2024-10-01");
    }

    private static List<string> Findings(JsonElement body, string property)
    {
        var findings = Property(body, property);
        if (findings.ValueKind != JsonValueKind.Array)
            throw WorkflowValidationException.Unavailable("The flow checker response must contain errors and warnings arrays.");
        var messages = new List<string>();
        foreach (var finding in findings.EnumerateArray())
        {
            var description = Property(finding, "errorDescription");
            if (description.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(description.GetString()))
                throw WorkflowValidationException.Unavailable("The flow checker returned an incomplete finding.");
            if (messages.Count < 10)
            {
                var text = description.GetString()!;
                messages.Add(TerminalText.Sanitize(text.Length > 400 ? text[..400] : text));
            }
        }
        if (findings.GetArrayLength() > messages.Count)
            messages.Add($"The flow checker returned {findings.GetArrayLength() - messages.Count} additional {property}.");
        return messages;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private sealed record ValidationInput(Guid WorkflowId, JsonElement Definition, bool HasDesignerGraph,
        string FolderPath, string Source, string Metadata)
    {
        internal async Task RequireUnchangedAsync(CancellationToken cancellationToken)
        {
            try
            {
                var source = await File.ReadAllTextAsync(Path.Combine(FolderPath, WorkflowWorkspace.DefinitionFileName), cancellationToken).ConfigureAwait(false);
                var metadata = await File.ReadAllTextAsync(Path.Combine(FolderPath, WorkflowWorkspace.MetadataFileName), cancellationToken).ConfigureAwait(false);
                if (!string.Equals(source, Source, StringComparison.Ordinal) || !string.Equals(metadata, Metadata, StringComparison.Ordinal))
                    throw WorkflowValidationException.Rejected("The local workflow changed during validation. Retry deployment with the intended files.");
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                throw WorkflowValidationException.Rejected("The local workflow files could not be rechecked after validation.");
            }
        }
    }
}

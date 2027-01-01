using System.Globalization;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Operations;

/// <summary>Names an AMS agent by id or by name in its home environment.</summary>
public abstract record AgentAmsRequest
{
    /// <summary>The agent id, which wins over the name.</summary>
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }

    /// <summary>The agent's home environment, or null for the active environment.</summary>
    public string? EnvironmentId { get; init; }
}

/// <summary>Lists the code agents of an AMS home environment.</summary>
public sealed record AgentAmsListRequest
{
    /// <summary>The home environment, or null for the active environment.</summary>
    public string? EnvironmentId { get; init; }
}

/// <summary>Reads an AMS agent with its deployments and kept bots.</summary>
public sealed record AgentAmsShowRequest : AgentAmsRequest;

/// <summary>Renames an AMS agent or changes its description.</summary>
public sealed record AgentAmsUpdateRequest : AgentAmsRequest
{
    public string? NewName { get; init; }
    public string? Description { get; init; }
}

/// <summary>Deletes an AMS agent with every deployment record and bot it owns, after confirmation.</summary>
public sealed record AgentAmsDeleteRequest : AgentAmsRequest
{
    public bool NonInteractive { get; init; }
}

/// <summary>Lists the package uploads of an AMS agent with the deployments that run each.</summary>
public sealed record AgentCommitListRequest : AgentAmsRequest;

/// <summary>A bot that AMS keeps from the deleted record of a live deployment until a later deploy of the agent takes it over or the agent is deleted.</summary>
public sealed record AgentAmsKeptBot
{
    public required string DeploymentId { get; init; }
    public string? DeploymentName { get; init; }
    public string? EnvironmentId { get; init; }
    public string? DeploymentType { get; init; }
    public string? EntraAppId { get; init; }
    public string? BotName { get; init; }
    public DateTimeOffset? DeletedTime { get; init; }

    /// <summary>Renders kept bots as a table, or nothing when there are none.</summary>
    public static IReadOnlyList<string> Table(IReadOnlyList<AgentAmsKeptBot> keptBots) => keptBots.Count == 0 ? [] : TextGrid.RenderTable("Bots kept from deleted deployment records", ["DEPLOYMENT", "ID", "ENVIRONMENT", "BOT", "DELETED"], [.. keptBots.Select(bot => new[] { TextGrid.DescribeOrDash(bot.DeploymentName), bot.DeploymentId, TextGrid.DescribeOrDash(bot.EnvironmentId), TextGrid.DescribeOrDash(bot.BotName), TextGrid.DescribeTimestamp(bot.DeletedTime) })]);
}

/// <summary>A deployment, or a kept bot, that an agent delete removed.</summary>
public sealed record AgentAmsRemovedDeployment
{
    public required string DeploymentId { get; init; }
    public string? DeploymentName { get; init; }
    public string? EnvironmentId { get; init; }
    public string? DeploymentType { get; init; }

    /// <summary>The deployment's bot, or null when it never got one.</summary>
    public string? BotName { get; init; }
    public bool BotDeleted { get; init; }
}

/// <summary>A hosting runtime copy or managed identity registration of a deployment that AMS keeps until it can remove it.</summary>
public sealed record AgentAmsKeptResource
{
    public required string DeploymentId { get; init; }
    public string? EnvironmentId { get; init; }

    /// <summary>The managed identity of a kept registration, or null for a hosting runtime copy.</summary>
    public string? ManagedIdentityId { get; init; }
}

/// <summary>An AMS agent as the agent commands show it.</summary>
public sealed record AgentAmsRecord
{
    public required string AgentId { get; init; }
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public required string AgentType { get; init; }
    public string? State { get; init; }
    public bool IsDeleting { get; init; }
    public required string TenantId { get; init; }
    public required string EnvironmentId { get; init; }
    public string? Language { get; init; }
    public string? LanguageVersion { get; init; }
    public DateTimeOffset? CreatedTime { get; init; }
    public DateTimeOffset? ChangedTime { get; init; }

    /// <summary>Returns the lines that describe the agent.</summary>
    public IReadOnlyList<string> DetailLines() =>
    [
        $"  agent: {TextGrid.DescribeOrDash(DisplayName)} ({AgentId})",
        $"  type: {AgentType}; language: {TextGrid.DescribeOrDash(Language)} {LanguageVersion}".TrimEnd(),
        .. Description is null ? Array.Empty<string>() : [$"  description: {Description}"],
        $"  home environment: {EnvironmentId} (tenant {TenantId})",
        $"  state: {TextGrid.DescribeOrDash(State)}{(IsDeleting ? ", being deleted" : string.Empty)}",
        $"  changed: {TextGrid.DescribeTimestamp(ChangedTime)}",
    ];
}

/// <summary>The code agents of an AMS home environment.</summary>
public sealed record AgentAmsListResult : ITextGridRenderable
{
    public int SchemaVersion { get; init; } = 1;
    public required string EnvironmentId { get; init; }
    public required IReadOnlyList<AgentAmsRecord> Agents { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines() => Agents.Count == 0
        ? [$"Environment {EnvironmentId} has no code agents."]
        : TextGrid.RenderTable($"Code agents of environment {EnvironmentId}", ["NAME", "ID", "STATE", "CHANGED"], [.. Agents.Select(agent => new[] { TextGrid.DescribeOrDash(agent.DisplayName), agent.AgentId, TextGrid.DescribeOrDash(agent.State), TextGrid.DescribeTimestamp(agent.ChangedTime) })]);
}

/// <summary>An AMS agent with a summary of its deployments and the bots kept from deleted deployment records.</summary>
public sealed record AgentAmsShowResult : ITextGridRenderable
{
    public int SchemaVersion { get; init; } = 1;
    public required AgentAmsRecord Agent { get; init; }

    /// <summary>Whether AMS listed the agent's deployments; false when the list is not enabled.</summary>
    public required bool DeploymentsAvailable { get; init; }
    public required IReadOnlyList<AgentDeploymentAmsRecord> Deployments { get; init; }
    public required IReadOnlyList<AgentAmsKeptBot> KeptBots { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines() =>
    [
        $"Agent {TextGrid.DescribeOrDash(Agent.DisplayName)} ({Agent.AgentId})",
        .. Agent.DetailLines(),
        .. !DeploymentsAvailable ? ["Deployments: unavailable; AMS does not list deployments in this environment yet."]
            : Deployments.Count == 0 ? ["Deployments: none."]
            : AgentDeploymentAmsRecord.Table("Deployments", Deployments),
        .. AgentAmsKeptBot.Table(KeptBots),
    ];
}

/// <summary>An AMS agent after its name or description changed.</summary>
public sealed record AgentAmsUpdateResult : ITextGridRenderable
{
    /// <summary>The status of an agent that AMS changed.</summary>
    public const string UpdatedStatus = "agent-updated";

    public int SchemaVersion { get; init; } = 1;
    public required string Status { get; init; }
    public required AgentAmsRecord Agent { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines() => [$"Agent {TextGrid.DescribeOrDash(Agent.DisplayName)} ({Agent.AgentId}) updated.", .. Agent.DetailLines()];
}

/// <summary>What an AMS agent delete removed and what AMS still keeps, or why nothing was deleted.</summary>
public sealed record AgentAmsDeleteResult : ITextGridRenderable
{
    /// <summary>The status of an agent that AMS deleted.</summary>
    public const string DeletedStatus = "agent-deleted";

    /// <summary>The status of an agent that AMS had already deleted and whose delete it finished.</summary>
    public const string FinishedStatus = "agent-delete-finished";

    public int SchemaVersion { get; init; } = 1;
    public required string Status { get; init; }
    public required string AgentId { get; init; }

    /// <summary>The agent's home environment, where a later agent delete finishes what AMS keeps.</summary>
    public required string EnvironmentId { get; init; }

    public string? DisplayName { get; init; }
    public IReadOnlyList<AgentAmsRemovedDeployment> Deployments { get; init; } = [];
    public IReadOnlyList<AgentAmsRemovedDeployment> KeptBots { get; init; } = [];

    /// <summary>The hosting runtime copies that AMS keeps until it can remove them.</summary>
    public IReadOnlyList<AgentAmsKeptResource> RuntimeCopiesKept { get; init; } = [];

    /// <summary>The managed identity registrations that AMS keeps until it can remove them.</summary>
    public IReadOnlyList<AgentAmsKeptResource> PpmiRegistrationsKept { get; init; } = [];

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines() => Status switch
    {
        DeletedStatus => [$"Agent {TextGrid.DescribeOrDash(DisplayName)} ({AgentId}) deleted.", "Removed:", .. RemovedLines(), "  the agent record", .. KeptLines()],
        FinishedStatus => [$"Agent {AgentId} was already deleted; AMS finished its delete.", .. Deployments.Count + KeptBots.Count == 0 ? Array.Empty<string>() : ["Removed:", .. RemovedLines()], .. KeptLines()],
        _ => AgentAmsConfirmation.StoppedLines(Status, DisplayName ?? AgentId),
    };

    private static string BotText(AgentAmsRemovedDeployment deployment) => deployment.BotName is null ? ", no bot" : deployment.BotDeleted ? $", bot {deployment.BotName} deleted" : $", bot {deployment.BotName} already gone";

    private IEnumerable<string> RemovedLines() =>
    [
        .. Deployments.Select(deployment => $"  deployment {TextGrid.DescribeOrDash(deployment.DeploymentName)} ({deployment.DeploymentId}, {TextGrid.DescribeOrDash(deployment.DeploymentType)}) in {TextGrid.DescribeOrDash(deployment.EnvironmentId)}{BotText(deployment)}"),
        .. KeptBots.Select(bot => $"  kept bot of deleted deployment {TextGrid.DescribeOrDash(bot.DeploymentName)} ({bot.DeploymentId}){BotText(bot)}"),
    ];

    private IEnumerable<string> KeptLines() => RuntimeCopiesKept.Count + PpmiRegistrationsKept.Count == 0 ? [] :
    [
        $"Still kept by AMS until it can remove them; a later `msagent agent delete --agent-id {AgentId} --environment-id {EnvironmentId}` tries again:",
        .. RuntimeCopiesKept.Select(copy => $"  hosting runtime copy of deployment {copy.DeploymentId} in {TextGrid.DescribeOrDash(copy.EnvironmentId)}"),
        .. PpmiRegistrationsKept.Select(registration => $"  managed identity registration of deployment {registration.DeploymentId} in {TextGrid.DescribeOrDash(registration.EnvironmentId)}{(registration.ManagedIdentityId is null ? string.Empty : $", identity {registration.ManagedIdentityId}")}"),
    ];
}

/// <summary>One package upload of an AMS agent with the deployments that run it.</summary>
public sealed record AgentCommitRecord
{
    /// <summary>The commit of the upload, or null for an upload made before AMS recorded commits.</summary>
    public string? CommitId { get; init; }
    public required string PackageRevisionId { get; init; }
    public DateTimeOffset? CreatedTime { get; init; }
    public long? SizeInBytes { get; init; }
    public string? Sha256 { get; init; }

    /// <summary>The names of the deployments that run the upload.</summary>
    public required IReadOnlyList<string> Deployments { get; init; }
}

/// <summary>The package uploads of an AMS agent, newest first.</summary>
public sealed record AgentCommitListResult : ITextGridRenderable
{
    public int SchemaVersion { get; init; } = 1;
    public required string AgentId { get; init; }

    /// <summary>Whether AMS listed the agent's deployments; false when the list is not enabled.</summary>
    public required bool DeploymentsAvailable { get; init; }
    public required IReadOnlyList<AgentCommitRecord> Commits { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<string> ToTextLines() =>
    [
        .. Commits.Count == 0
            ? [$"Agent {AgentId} has no uploads."]
            : TextGrid.RenderTable($"Commits of agent {AgentId}, newest first", ["COMMIT", "UPLOADED", "SIZE", "DEPLOYMENTS"], [.. Commits.Select(commit => new[] { TextGrid.DescribeOrDash(commit.CommitId), TextGrid.DescribeTimestamp(commit.CreatedTime), commit.SizeInBytes?.ToString(CultureInfo.InvariantCulture) ?? TextGrid.Dash, DeploymentsText(commit) })]),
        .. DeploymentsAvailable ? Array.Empty<string>() : ["Deployments: unavailable; AMS does not list deployments in this environment yet."],
    ];

    private string DeploymentsText(AgentCommitRecord commit) => !DeploymentsAvailable ? TextGrid.Dash : commit.Deployments.Count == 0 ? TextGrid.Dash : string.Join(", ", commit.Deployments);
}

/// <summary>The statuses and text that the AMS deletes asking for confirmation share.</summary>
public static class AgentAmsConfirmation
{
    /// <summary>The status of a delete the operator declined.</summary>
    public const string CancelledStatus = "cancelled";

    /// <summary>The status of a delete whose confirmation did not match the name.</summary>
    public const string NameMismatchStatus = "name-mismatch";

    /// <summary>Returns the text of a delete that stopped before changing anything.</summary>
    public static IReadOnlyList<string> StoppedLines(string status, string name) => status == NameMismatchStatus ? [$"The name typed did not match '{name}'; nothing was deleted."] : ["Delete cancelled; nothing was deleted."];

    /// <summary>Returns the line that says whether a live deployment still answers once its record is deleted and what AMS keeps of it.</summary>
    public static string DeletedLiveDeploymentLine(AgentDeploymentAmsRecord deployment) => StopsAnsweringWithItsRecord(deployment)
        ? $"Stopped answering: the deployment no longer answers in environment {deployment.TargetEnvironmentId}; AMS keeps {(deployment.BotService is { } botService ? $"its Azure Bot Service instance {botService.Name} and AHRG's copy. {TakeoverSentence("them")}" : $"AHRG's copy. {TakeoverSentence("it")}")}"
        : $"{(deployment.State == AmsDeploymentResult.DeployingState ? $"May still be answering: its last deploy is still running or failed, so whether the deployment still answers in environment {deployment.TargetEnvironmentId}{ThroughItsBot(deployment)} depends on how far that deploy got" : $"Still running: the deployment keeps answering in environment {deployment.TargetEnvironmentId}{ThroughItsBot(deployment)}")}. {TakeoverSentence("it")}";

    /// <summary>Returns what becomes of a live deployment, and what AMS keeps of it, once its record is deleted.</summary>
    public static IReadOnlyList<string> LiveDeploymentKeptLines(AgentDeploymentAmsRecord deployment) =>
    [
        DeletedLiveDeploymentLine(deployment),
        "Until then, its channels and OAuth connections cannot be changed and AMS issues no new Direct Line tokens for it. `msagent agent show` lists the kept bot.",
    ];

    private static bool StopsAnsweringWithItsRecord(AgentDeploymentAmsRecord deployment) => deployment.State == AmsDeploymentResult.DeployedState && deployment.Kind == AgentDeploymentAmsRecord.PackageKind && Guid.TryParse(deployment.TargetEnvironmentId, out var targetEnvironmentId) && Guid.TryParse(deployment.HomeEnvironmentId, out var homeEnvironmentId) && targetEnvironmentId == homeEnvironmentId && (deployment.BotService?.Endpoint is null || string.Equals(deployment.BotService.Endpoint, deployment.Endpoint, StringComparison.Ordinal));

    private static string ThroughItsBot(AgentDeploymentAmsRecord deployment) => deployment.BotService is null ? string.Empty : $" through its Azure Bot Service instance {deployment.BotService.Name}";

    private static string TakeoverSentence(string pronoun) => $"A later deploy of the agent in this environment takes {pronoun} over, and `msagent agent delete` removes {pronoun}.";
}

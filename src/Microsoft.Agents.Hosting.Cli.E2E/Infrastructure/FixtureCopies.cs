using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync;

namespace Microsoft.Agents.Hosting.Cli.E2E.Infrastructure;

public static class FixtureCopies
{
    private const int ConnectorMarkerLength = 6;

    private const int MaximumConnectorDisplayNameLength = 30;

    internal static readonly string[] LocalStateFolders = [".config", ".mcs"];

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static void CopyTree(string source, string destination, bool keepLocalState) => CopyTree(source, destination, keepLocalState, relative => relative);

    public static void CopyWorkflow(string source, string destination, string displayName, Guid workflowId, bool keepLocalState)
    {
        var fixtureFolder = Path.Combine(WorkflowWorkspace.WorkflowsFolderName, Path.GetFileName(Directory.EnumerateDirectories(WorkflowWorkspace.WorkflowsDirectory(source)).Single()));
        var workflowFolder = Path.Combine(WorkflowWorkspace.WorkflowsFolderName, WorkflowWorkspace.FolderNameFor(displayName, workflowId));

        CopyTree(source, destination, keepLocalState, relative => IsWithin(relative, fixtureFolder) ? workflowFolder + relative[fixtureFolder.Length..] : relative);
        Reidentify(Path.Combine(destination, workflowFolder), displayName, workflowId);
    }

    public static void Reidentify(string workflowFolder, string displayName, Guid workflowId)
    {
        var metadataPath = Path.Combine(workflowFolder, WorkflowWorkspace.MetadataFileName);

        File.WriteAllLines(metadataPath, File.ReadAllLines(metadataPath).Select(line => Reidentified(line, Path.GetFileName(workflowFolder), displayName, workflowId)));
    }

    /// <summary>Copies an agent workspace, giving each custom connector in it an identity of its own so a deploy creates it instead of updating another copy's.</summary>
    /// <param name="source">The workspace to copy.</param>
    /// <param name="destination">The directory the copy is written to.</param>
    /// <param name="keepLocalState">Whether the copy keeps the source's local state folders.</param>
    /// <returns>The ids the copy's custom connectors were given.</returns>
    public static IReadOnlyList<string> CopyAgent(string source, string destination, bool keepLocalState)
    {
        var connectorsDirectory = Path.Combine(source, CustomConnectorLayout.FolderName);
        var connectors = Directory.Exists(connectorsDirectory) ? Directory.GetDirectories(connectorsDirectory).Order(StringComparer.Ordinal).Select(PlanConnectorCopy).ToArray() : [];

        CopyTree(source, destination, keepLocalState, relative => connectors.FirstOrDefault(connector => IsWithin(relative, connector.SourceFolder)) is { } connector ? connector.Folder + relative[connector.SourceFolder.Length..] : relative);

        foreach (var connector in connectors)
        {
            File.WriteAllText(Path.Combine(destination, connector.Folder, CustomConnectorLayout.MetadataFileName), connector.Metadata);
        }

        if (connectors.Length > 0)
        {
            FileTree.RewriteText(destination, LocalStateFolders, text => connectors.Aggregate(text, (remapped, connector) => remapped.Replace(ApiPath(connector.SourceInternalId), ApiPath(connector.InternalId), StringComparison.OrdinalIgnoreCase)));
        }

        return [.. connectors.Select(connector => connector.Id)];
    }

    public static string Yaml(string value) =>
        value.Length > 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_' or '.') && value[0] != ' ' && value[^1] != ' '
            ? value
            : "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static void CopyTree(string source, string destination, bool keepLocalState, Func<string, string> relocate)
    {
        if (!Directory.Exists(source))
        {
            throw new E2EException($"The fixture {source} is missing.");
        }

        FileTree.CopyTree(source, destination, relative => keepLocalState || !IsLocalState(relative) ? relocate(relative) : null);
    }

    private static string Reidentified(string line, string folderName, string displayName, Guid workflowId) =>
        line.StartsWith("workflowId:", StringComparison.Ordinal) ? $"workflowId: {workflowId}"
        : line.StartsWith("name:", StringComparison.Ordinal) ? $"name: {Yaml(displayName)}"
        : line.StartsWith("jsonFileName:", StringComparison.Ordinal) ? $"jsonFileName: {WorkflowWorkspace.WorkflowsFolderName}/{folderName}/{WorkflowWorkspace.DefinitionFileName}"
        : line;

    private static bool IsWithin(string relative, string folder) =>
        relative.Equals(folder, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalState(string relative) => LocalStateFolders.Any(folder => relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase));

    private static ConnectorCopy PlanConnectorCopy(string folder)
    {
        var metadataPath = Path.Combine(folder, CustomConnectorLayout.MetadataFileName);
        var metadata = JsonNode.Parse(File.ReadAllText(metadataPath)) as JsonObject ?? throw new E2EException($"{metadataPath} holds no custom connector metadata.");
        var name = MetadataText(metadata, "name");
        var displayName = MetadataText(metadata, "displayname");
        var internalId = MetadataText(metadata, "connectorinternalid");

        if (name is null || displayName is null || internalId is null || CustomConnectorInternalId.ConformingSuffixOf(name, displayName, internalId) is not { } environmentSuffix)
        {
            throw new E2EException($"{metadataPath} names a custom connector whose internal id isn't derived from its name and display name, so a copy can't be given an identity of its own.");
        }

        var id = Guid.NewGuid();
        var marker = id.ToString("N")[..ConnectorMarkerLength];
        var copyName = name + marker;
        var copyDisplayName = MarkedDisplayName(displayName, marker);
        var copyInternalId = CustomConnectorInternalId.Derive(copyName, copyDisplayName, environmentSuffix);
        var folderName = $"{copyName}-{id:D}";
        var sourcePrefix = $"{CustomConnectorLayout.FolderName}/{Path.GetFileName(folder)}/";
        var identity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["connectorid"] = id.ToString("D"), ["name"] = copyName, ["displayname"] = copyDisplayName, ["connectorinternalid"] = copyInternalId };

        foreach (var key in metadata.Select(property => property.Key).ToArray())
        {
            if (identity.TryGetValue(key, out var replacement))
            {
                metadata[key] = replacement;
            }
            else if (metadata[key] is JsonValue value && value.TryGetValue<string>(out var path) && path.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
            {
                metadata[key] = $"{CustomConnectorLayout.FolderName}/{folderName}/{path[sourcePrefix.Length..]}";
            }
        }

        return new ConnectorCopy(id.ToString("D"), Path.Combine(CustomConnectorLayout.FolderName, Path.GetFileName(folder)), Path.Combine(CustomConnectorLayout.FolderName, folderName), internalId, copyInternalId, metadata.ToJsonString(IndentedJson));
    }

    private static string? MetadataText(JsonObject metadata, string key) => metadata.FirstOrDefault(property => string.Equals(property.Key, key, StringComparison.OrdinalIgnoreCase)).Value is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string MarkedDisplayName(string displayName, string marker)
    {
        var permitted = new string([.. displayName.Select(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-' or '_' ? character : ' ')]).Trim(' ', '-', '_');
        var room = MaximumConnectorDisplayNameLength - marker.Length - 1;
        var stem = permitted.Length > room ? permitted[..room].TrimEnd(' ', '-', '_') : permitted;

        return stem.Length == 0 ? marker : $"{stem} {marker}";
    }

    private static string ApiPath(string internalId) => $"/apis/{internalId}";

    private sealed record ConnectorCopy(string Id, string SourceFolder, string Folder, string SourceInternalId, string InternalId, string Metadata);
}

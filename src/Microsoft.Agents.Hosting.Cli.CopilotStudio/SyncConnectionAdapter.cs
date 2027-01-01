using System.Collections.Frozen;
using Microsoft.Agents.Hosting.Cli.Core.Auth;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.ManagedAgents;
using Microsoft.Agents.Hosting.Cli.Core.Ports;
using Microsoft.Agents.ObjectModel;
using Microsoft.CopilotStudio.McsCore;
using Microsoft.CopilotStudio.Sync;
using Microsoft.CopilotStudio.Sync.Dataverse;

namespace Microsoft.Agents.Hosting.Cli.CopilotStudio;

/// <summary>
/// Implements connection discovery and binding over the sync library's connection-management service.
/// </summary>
public sealed class SyncConnectionAdapter : ICopilotConnectionPort, IConnectorCatalogPort
{
    private const string PowerAppsResource = "https://api.bap.microsoft.com";

    private readonly IConnectionManagementService _connections;
    private readonly IWorkflowActivationService _workflows;
    private readonly IWorkspaceSynchronizer _synchronizer;
    private readonly ISyncDataverseClient _dataverseClient;
    private readonly IConnectionCatalogClient _catalogClient;
    private readonly ITokenProvider _tokenProvider;
    private readonly IProfileCredentialProvider? _profileCredentials;
    private readonly AgentHostDataverseHttpClientAccessor _httpClientAccessor;
    private readonly IFileAccessorFactory _fileAccessors;
    private readonly DataverseWebApiClient _webApi;
    private readonly Func<Core.Environments.CoreServicesClusterCategory> _cluster;

    /// <summary>Creates the adapter.</summary>
    /// <param name="connections">The library's connection-management service.</param>
    /// <param name="workflows">Reports which workflows exist and which references they need.</param>
    /// <param name="synchronizer">Reads the workspace definition that declares the references.</param>
    /// <param name="dataverseClient">Reads and writes the binding state.</param>
    /// <param name="catalogClient">Lists existing connections per connector.</param>
    /// <param name="tokenProvider">Acquires the Power Apps catalog token.</param>
    /// <param name="httpClientAccessor">Targets the Dataverse organization.</param>
    /// <param name="fileAccessors">Opens the workspace the sync library stores its state in.</param>
    /// <param name="webApi">Deletes the connectionreference record.</param>
    /// <param name="cluster">The cluster category the environment belongs to.</param>
    /// <param name="profileCredentials">Acquires service credentials for captured profiles.</param>
    public SyncConnectionAdapter(IConnectionManagementService connections, IWorkflowActivationService workflows, IWorkspaceSynchronizer synchronizer, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, ITokenProvider tokenProvider, AgentHostDataverseHttpClientAccessor httpClientAccessor, IFileAccessorFactory fileAccessors, DataverseWebApiClient webApi, Core.Environments.CoreServicesClusterCategory cluster,
        IProfileCredentialProvider? profileCredentials = null)
        : this(connections, workflows, synchronizer, dataverseClient, catalogClient, tokenProvider, httpClientAccessor, fileAccessors, webApi, () => cluster, profileCredentials)
    {
    }

    internal SyncConnectionAdapter(IConnectionManagementService connections, IWorkflowActivationService workflows, IWorkspaceSynchronizer synchronizer, ISyncDataverseClient dataverseClient, IConnectionCatalogClient catalogClient, ITokenProvider tokenProvider, AgentHostDataverseHttpClientAccessor httpClientAccessor, IFileAccessorFactory fileAccessors, DataverseWebApiClient webApi, Func<Core.Environments.CoreServicesClusterCategory> cluster,
        IProfileCredentialProvider? profileCredentials = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _workflows = workflows ?? throw new ArgumentNullException(nameof(workflows));
        _synchronizer = synchronizer ?? throw new ArgumentNullException(nameof(synchronizer));
        _dataverseClient = dataverseClient ?? throw new ArgumentNullException(nameof(dataverseClient));
        _catalogClient = catalogClient ?? throw new ArgumentNullException(nameof(catalogClient));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _profileCredentials = profileCredentials;
        _httpClientAccessor = httpClientAccessor ?? throw new ArgumentNullException(nameof(httpClientAccessor));
        _fileAccessors = fileAccessors ?? throw new ArgumentNullException(nameof(fileAccessors));
        _webApi = webApi ?? throw new ArgumentNullException(nameof(webApi));
        _cluster = cluster ?? throw new ArgumentNullException(nameof(cluster));
    }

    /// <inheritdoc />
    public async Task<CopilotConnectionSnapshot> ReadConnectionsAsync(CopilotEnvironmentContext environment, string projectDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);

        using var lease = await DataverseTargeting.EnterAsync(_dataverseClient, cancellationToken).ConfigureAwait(false);
        using var scope = DataverseTargeting.Connect(_dataverseClient, _httpClientAccessor, environment);

        var (workspaceFolder, definition, context) = await OpenAsync(environment, projectDirectory, cancellationToken).ConfigureAwait(false);
        var views = await _connections.GetAgentConnectionViewsAsync(workspaceFolder, definition, _dataverseClient, _catalogClient, context, cancellationToken).ConfigureAwait(false);

        RecordConnectionsCache(workspaceFolder, views);

        var workflowReferences = WorkflowConnectionReferences(workspaceFolder);
        var workflows = TranslateWorkflows(_workflows.GetWorkflowStatusViews(workspaceFolder, views), views, workflowReferences, WorkflowWorkspace.IsStandaloneWorkspace(projectDirectory));

        return new CopilotConnectionSnapshot
        {
            References = Translate(views, views.Count == 0 || workflowReferences is null ? FrozenSet<string>.Empty : await EndUserReferencesAsync(projectDirectory, workspaceFolder, definition, workflows, workflowReferences, cancellationToken).ConfigureAwait(false)),
            Workflows = workflows,
        };
    }

    private async Task<IReadOnlySet<string>> EndUserReferencesAsync(string workspaceDirectory, DirectoryPath workspaceFolder, DefinitionBase definition, IReadOnlyList<CopilotWorkflowView> workflows, IReadOnlyDictionary<string, IReadOnlyList<string>> workflowReferences, CancellationToken cancellationToken)
    {
        var collections = await ReadComponentCollectionsAsync(workspaceDirectory, workspaceFolder, cancellationToken).ConfigureAwait(false);

        if (collections is null)
        {
            return FrozenSet<string>.Empty;
        }

        var references = new EndUserConnectionReferences().Add(definition).AddOtherUses(workflows.SelectMany(workflow => workflow.ConnectionReferences)).AddOtherUses(workflowReferences.Values.SelectMany(names => names));

        foreach (var collection in collections)
        {
            references.Add(collection.Definition);
        }

        if (references.IsEmpty)
        {
            return FrozenSet<string>.Empty;
        }

        foreach (var collection in collections)
        {
            if (WorkflowConnectionReferences(collection.Folder) is not { } collectionWorkflowReferences)
            {
                return FrozenSet<string>.Empty;
            }

            references.AddOtherUses(collectionWorkflowReferences.Values.SelectMany(names => names));
        }

        return references.Names;
    }

    private async Task<IReadOnlyList<(DirectoryPath Folder, DefinitionBase Definition)>?> ReadComponentCollectionsAsync(string workspaceDirectory, DirectoryPath workspaceFolder, CancellationToken cancellationToken)
    {
        var fileAccessor = _fileAccessors.Create(workspaceFolder);
        var referencesPath = new AgentFilePath(AgentConfigLocator.ReferencesFileName);

        if (!fileAccessor.Exists(referencesPath))
        {
            return [];
        }

        var locator = new AgentConfigLocator();
        var collections = locator.ComponentCollectionDirectories(workspaceDirectory, locator.EnclosingProjectDirectory(workspaceDirectory));

        if (collections.Missing.Count > 0 || !EveryCollectionNamesItsDirectory(fileAccessor, referencesPath))
        {
            return null;
        }

        var read = new List<(DirectoryPath Folder, DefinitionBase Definition)>(collections.Found.Count);

        foreach (var collection in collections.Found)
        {
            var folder = new DirectoryPath(collection.Replace('\\', '/'));

            try
            {
                read.Add((folder, await WorkspaceDefinitionReader.ReadAsync(_synchronizer, folder, checkKnowledgeFiles: false, cancellationToken).ConfigureAwait(false)));
            }
            catch (Exception failure) when (failure is CopilotStudioException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return read;
    }

    private static bool EveryCollectionNamesItsDirectory(IFileAccessor fileAccessor, AgentFilePath referencesPath)
    {
        try
        {
            return CodeSerializer.Deserialize<ReferencesSourceFile>(ReadText(fileAccessor, referencesPath)) is { } references && references.ComponentCollections.All(collection => !string.IsNullOrWhiteSpace(collection.Directory));
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return false;
        }
    }

    private Dictionary<string, IReadOnlyList<string>>? WorkflowConnectionReferences(DirectoryPath folder)
    {
        var fileAccessor = _fileAccessors.Create(folder);
        var references = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var metadataPath in fileAccessor.ListFiles(WorkflowWorkspace.WorkflowsFolderName, WorkflowWorkspace.MetadataFileName).Where(path => path.ToString().Count(character => character == '/') == 2))
            {
                if (ConnectionReferencesOf(fileAccessor, metadataPath) is not { } names)
                {
                    return null;
                }

                references[metadataPath.ToString()] = names;
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            return null;
        }

        return references;
    }

    private static IReadOnlyList<string>? ConnectionReferencesOf(IFileAccessor fileAccessor, AgentFilePath metadataPath)
    {
        var definitionPath = new AgentFilePath($"{metadataPath.ParentDirectoryName.TrimEnd('/')}/{WorkflowWorkspace.DefinitionFileName}");
        IReadOnlyList<WorkflowConnectionReference> defined = [];

        return WorkflowMetadataFile.ReadStrict(ReadText(fileAccessor, metadataPath)) is { } metadata && (!fileAccessor.Exists(definitionPath) || WorkflowDefinitionFile.TryGetConnectionReferences(ReadText(fileAccessor, definitionPath), out defined))
            ? [.. (metadata.ConnectionReferences ?? []).Concat(defined.Select(reference => reference.LogicalName)).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase)]
            : null;
    }

    private static string ReadText(IFileAccessor fileAccessor, AgentFilePath path)
    {
        using var reader = new StreamReader(fileAccessor.OpenRead(path));

        return reader.ReadToEnd();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ReadDeclaredConnectorsAsync(CopilotEnvironmentContext environment, string projectDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);

        using var lease = await DataverseTargeting.EnterAsync(_dataverseClient, cancellationToken).ConfigureAwait(false);
        using var scope = DataverseTargeting.Connect(_dataverseClient, _httpClientAccessor, environment);

        var (workspaceFolder, definition) = await ReadWorkspaceAsync(projectDirectory, cancellationToken).ConfigureAwait(false);
        var views = await _connections.GetAgentConnectionViewsAsync(workspaceFolder, definition, _dataverseClient, _catalogClient, ContextFor(ResolvePowerAppsTarget(environment)), cancellationToken).ConfigureAwait(false);

        return [.. views
            .Where(view => view.IsDeclared)
            .Select(view => string.IsNullOrWhiteSpace(view.ConnectorId) ? view.ConnectorName ?? string.Empty : view.ConnectorId)
            .Where(connectorId => !string.IsNullOrWhiteSpace(connectorId))];
    }

    /// <summary>
    /// Writes what the service just reported into the library's connections cache.
    /// </summary>
    /// <param name="workspaceFolder">The workspace the views belong to.</param>
    /// <param name="views">The connection views the service returned.</param>
    private void RecordConnectionsCache(DirectoryPath workspaceFolder, IReadOnlyList<AgentConnectionView> views)
    {
        try
        {
            _connections.WriteConnectionsCache(workspaceFolder, views);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw CopilotStudioException.ConnectionStateNotRecorded(workspaceFolder.ToString(), failure.Message);
        }
    }

    /// <inheritdoc />
    public async Task BindAsync(CopilotEnvironmentContext environment, string projectDirectory, IReadOnlyList<CopilotConnectionBinding> bindings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(bindings);

        using var lease = await DataverseTargeting.EnterAsync(_dataverseClient, cancellationToken).ConfigureAwait(false);
        using var scope = DataverseTargeting.Connect(_dataverseClient, _httpClientAccessor, environment);

        var (workspaceFolder, definition, context) = await OpenAsync(environment, projectDirectory, cancellationToken).ConfigureAwait(false);

        var requests = bindings
            .Select(binding => new ConnectionBindingRequest { ConnectionReferenceLogicalName = binding.LogicalName, ConnectionId = binding.ConnectionId })
            .ToArray();

        await _connections.ApplyConnectionBindingsAsync(workspaceFolder, definition, _dataverseClient, _catalogClient, context, requests, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CopilotConnectorInfo>> ListConnectorsAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var connectors = await _catalogClient.ListConnectorsAsync(await PowerAppsContextAsync(environment, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

        return [.. connectors.Select(connector => new CopilotConnectorInfo
        {
            InternalId = connector.InternalId,
            DisplayName = string.IsNullOrWhiteSpace(connector.DisplayName) ? connector.InternalId : connector.DisplayName,
            Publisher = string.IsNullOrWhiteSpace(connector.Publisher) ? null : connector.Publisher,
            Tier = string.IsNullOrWhiteSpace(connector.Tier) ? null : connector.Tier,
        })];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CopilotConnectionCandidate>> ListConnectionsAsync(CopilotEnvironmentContext environment, string connectorInternalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorInternalId);

        var context = await PowerAppsContextAsync(environment, cancellationToken).ConfigureAwait(false);
        var connections = await ListConnectionsCoreAsync(context, connectorInternalId, cancellationToken).ConfigureAwait(false);

        return [.. connections.Select(connection => new CopilotConnectionCandidate
        {
            ConnectionId = connection.Name,
            DisplayName = string.IsNullOrWhiteSpace(connection.DisplayName) ? connection.Name : connection.DisplayName,
            Status = connection.Status,
            Owner = string.IsNullOrWhiteSpace(connection.Owner) ? null : connection.Owner,
        })];
    }

    private async Task<IReadOnlyList<ConnectionInstance>> ListConnectionsCoreAsync(PowerAppsContext context, string connectorInternalId, CancellationToken cancellationToken)
    {
        try
        {
            return await _catalogClient.ListConnectionsAsync(context, connectorInternalId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (PowerAppsFailure.IsNotFound(failure))
        {
            throw new ConnectorNotFoundException(connectorInternalId, context.EnvironmentId, failure);
        }
    }

    /// <inheritdoc />
    public async Task<string> CreateConnectionReferenceAsync(CopilotEnvironmentContext environment, string projectDirectory, string connectorInternalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorInternalId);

        var (workspaceFolder, definition) = await ReadWorkspaceAsync(projectDirectory, cancellationToken).ConfigureAwait(false);

        return await _connections.CreateConnectionReferenceForConnectorAsync(workspaceFolder, definition, connectorInternalId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CopilotConnectionReferenceRemoval> RemoveConnectionReferenceAsync(CopilotEnvironmentContext environment, string projectDirectory, string logicalName, bool confirmed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalName);

        using var lease = await DataverseTargeting.EnterAsync(_dataverseClient, cancellationToken).ConfigureAwait(false);
        using var scope = DataverseTargeting.Connect(_dataverseClient, _httpClientAccessor, environment);

        var (workspaceFolder, definition) = await ReadWorkspaceAsync(projectDirectory, cancellationToken).ConfigureAwait(false);
        var result = await _connections.RemoveConnectionReferenceAsync(workspaceFolder, definition, logicalName, confirmed, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<CopilotConnectionUsage> usages =
        [
            .. result.Usages.Select(usage => new CopilotConnectionUsage
            {
                FilePath = usage.FilePath,
                DisplayName = string.IsNullOrWhiteSpace(usage.DisplayName) ? null : usage.DisplayName,
            }),
        ];

        return result.Removed
            ? new CopilotConnectionReferenceRemoval(true, usages) { RecordDeleted = await RetireAsync(environment, workspaceFolder, logicalName, cancellationToken).ConfigureAwait(false) }
            : new CopilotConnectionReferenceRemoval(false, usages);
    }

    /// <summary>
    /// Retires a reference the workspace no longer declares, from the environment and then from the
    /// baseline. The baseline is only edited once the environment is known to hold no record, so a
    /// delete that failed never leaves the baseline claiming the reference is gone.
    /// </summary>
    private async Task<bool> RetireAsync(CopilotEnvironmentContext environment, DirectoryPath workspaceFolder, string logicalName, CancellationToken cancellationToken)
    {
        var deleted = await DeleteRecordAsync(environment, logicalName, cancellationToken).ConfigureAwait(false);

        RetireFromBaseline(workspaceFolder, logicalName);

        return deleted;
    }

    private async Task<bool> DeleteRecordAsync(CopilotEnvironmentContext environment, string logicalName, CancellationToken cancellationToken)
    {
        try
        {
            return await _webApi.DeleteConnectionReferenceAsync(environment, logicalName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw CopilotStudioException.ConnectionReferenceNotDeleted(logicalName, environment.EnvironmentId, failure);
        }
    }

    private void RetireFromBaseline(DirectoryPath workspaceFolder, string logicalName)
    {
        try
        {
            CloudCacheBaseline.RetireConnectionReference(_fileAccessors.Create(workspaceFolder), logicalName);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            throw CopilotStudioException.ConnectionReferenceCacheStale(logicalName, failure);
        }
    }

    /// <inheritdoc />
    public async Task<CopilotWorkflowActivation> SetWorkflowStatesAsync(CopilotEnvironmentContext environment, string projectDirectory, IReadOnlyList<CopilotWorkflowStateChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(changes);

        if (changes.Count == 0)
        {
            return new CopilotWorkflowActivation();
        }

        using var lease = await DataverseTargeting.EnterAsync(_dataverseClient, cancellationToken).ConfigureAwait(false);
        using var scope = DataverseTargeting.Connect(_dataverseClient, _httpClientAccessor, environment);

        var workspaceFolder = new DirectoryPath(projectDirectory.Replace('\\', '/'));
        var requests = changes
            .Where(change => Guid.TryParse(change.WorkflowId, out _))
            .Select(change => new WorkflowActivationRequest { WorkflowId = Guid.Parse(change.WorkflowId), Activate = change.Activate })
            .ToArray();

        var result = await _workflows.SetWorkflowActivationsAsync(workspaceFolder, requests, _dataverseClient, cancellationToken).ConfigureAwait(false);

        return new CopilotWorkflowActivation
        {
            Activated = [.. result.Workflows.Where(workflow => workflow.State == WorkflowState.Activated).Select(workflow => workflow.DisplayName).OrderBy(name => name, StringComparer.Ordinal)],
            Refused = string.IsNullOrWhiteSpace(result.Message) ? [] : [result.Message],
            Observed = WorkflowResponseStates.Observed(result.Workflows),
            ObservedById = WorkflowResponseStates.ObservedById(result.Workflows),
        };
    }

    /// <summary>
    /// Targets the Dataverse organization for the operations that follow.
    /// </summary>
    private async Task<(DirectoryPath Folder, DefinitionBase Definition, PowerAppsContext Context)> OpenAsync(CopilotEnvironmentContext environment, string projectDirectory, CancellationToken cancellationToken)
    {
        var (workspaceFolder, definition) = await ReadWorkspaceAsync(projectDirectory, cancellationToken).ConfigureAwait(false);

        return (workspaceFolder, definition, await PowerAppsContextAsync(environment, cancellationToken).ConfigureAwait(false));
    }

    private async Task<PowerAppsContext> PowerAppsContextAsync(CopilotEnvironmentContext environment, CancellationToken cancellationToken)
    {
        var target = ResolvePowerAppsTarget(environment);
        return ContextFor(target, await PowerAppsTokenAsync(target, cancellationToken).ConfigureAwait(false));
    }

    private readonly record struct ResolvedPowerAppsTarget(string EnvironmentId, string? TenantId,
        EnvironmentResolutionContext? Context, CoreServicesClusterCategory Cluster, string Resource);

    private ResolvedPowerAppsTarget ResolvePowerAppsTarget(CopilotEnvironmentContext environment)
    {
        var context = environment.Context;
        var cluster = SyncClusterCategory.For(context is not null
            ? Core.Environments.PowerAppsServiceTarget.ClusterFor(context)
            : _cluster());
        var resource = context is not null ? Core.Environments.PowerAppsServiceTarget.AudienceFor(context) : PowerAppsResource;
        return new(environment.EnvironmentId, environment.TenantId, context, cluster, resource);
    }

    private static PowerAppsContext ContextFor(ResolvedPowerAppsTarget target, string? accessToken = null) =>
        new()
        {
            AccessToken = accessToken!,
            EnvironmentId = target.EnvironmentId,
            ClusterCategory = target.Cluster,
        };

    private async Task<string> PowerAppsTokenAsync(ResolvedPowerAppsTarget target, CancellationToken cancellationToken)
    {
        var tokens = CapturedSyncTokenProvider.For(_tokenProvider, _profileCredentials, target.Context);
        return AcquiredTokenTenant.Require(
            await tokens.AcquireTokenSilentAsync(target.Resource, target.TenantId, cancellationToken).ConfigureAwait(false),
            target.TenantId);
    }

    private async Task<(DirectoryPath Folder, DefinitionBase Definition)> ReadWorkspaceAsync(string projectDirectory, CancellationToken cancellationToken)
    {
        var workspaceFolder = new DirectoryPath(projectDirectory.Replace('\\', '/'));

        return WorkflowWorkspace.IsStandaloneWorkspace(projectDirectory)
            ? (workspaceFolder, BotDefinition.Empty)
            : (workspaceFolder, await WorkspaceDefinitionReader.ReadAsync(_synchronizer, workspaceFolder, checkKnowledgeFiles: false, cancellationToken).ConfigureAwait(false));
    }

    private static IReadOnlyList<CopilotWorkflowView> TranslateWorkflows(IReadOnlyList<WorkflowStatusView> workflows, IReadOnlyList<AgentConnectionView> views, IReadOnlyDictionary<string, IReadOnlyList<string>>? workflowReferences, bool standalone) =>
        [.. workflows
            .Select(workflow =>
            {
                string[] unlisted = workflowReferences?.GetValueOrDefault(workflow.FilePath) is { } defined ? [.. defined.Except(workflow.ConnectionReferenceLogicalNames, StringComparer.OrdinalIgnoreCase)] : [];

                return new CopilotWorkflowView
                {
                    WorkflowId = workflow.WorkflowId,
                    DisplayName = string.IsNullOrWhiteSpace(workflow.DisplayName) ? workflow.WorkflowId : workflow.DisplayName,
                    FilePath = string.IsNullOrWhiteSpace(workflow.FilePath) ? null : workflow.FilePath,
                    ConnectionReferences = [.. workflow.ConnectionReferenceLogicalNames, .. unlisted],
                    CanEnable = workflow.CanEnable && unlisted.All(name => views.Any(view => view.BoundConnectionExists && string.Equals(view.ConnectionReferenceLogicalName, name, StringComparison.OrdinalIgnoreCase))),
                    IsActivatedLocally = standalone ? null : LocallyActivated(workflow.State),
                };
            })
            .OrderBy(workflow => workflow.DisplayName, StringComparer.Ordinal)];

    /// <summary>Reads the workspace's recorded state, leaving one it cannot settle unanswered.</summary>
    /// <param name="state">The state the workspace scan produced.</param>
    /// <returns>Whether it is running, or <see langword="null"/> when that is not one of the two.</returns>
    private static bool? LocallyActivated(WorkflowState state) => state switch
    {
        WorkflowState.Activated => true,
        WorkflowState.Draft => false,
        _ => null,
    };

    private static bool IsVerifiedBinding(AgentConnectionView view) =>
        view.BoundConnectionExists && !view.CatalogUnavailable && view.BoundConnectionId.Length > 0;

    private static IReadOnlyList<CopilotConnectionView> Translate(IReadOnlyList<AgentConnectionView> views, IReadOnlySet<string> endUserReferences) =>
        [.. views
            .Select(view => new CopilotConnectionView
            {
                LogicalName = view.ConnectionReferenceLogicalName,
                ConnectorId = string.IsNullOrWhiteSpace(view.ConnectorId) ? view.ConnectorName ?? string.Empty : view.ConnectorId,
                ConnectorName = string.IsNullOrWhiteSpace(view.ConnectorName) ? null : view.ConnectorName,
                BoundConnectionId = IsVerifiedBinding(view) ? view.BoundConnectionId : null,
                RecordedConnectionId = string.IsNullOrWhiteSpace(view.BoundConnectionId) ? null : view.BoundConnectionId,
                BoundConnectionExists = IsVerifiedBinding(view),
                CatalogUnavailable = view.CatalogUnavailable,
                IsDeclared = view.IsDeclared,
                EndUserCredentialsOnly = endUserReferences.Contains(view.ConnectionReferenceLogicalName),
                Usages = [.. view.Usages.Select(usage => new CopilotConnectionUsage
                {
                    FilePath = usage.FilePath,
                    DisplayName = string.IsNullOrWhiteSpace(usage.DisplayName) ? null : usage.DisplayName,
                })],
                Candidates = [.. view.Candidates.Select(candidate => new CopilotConnectionCandidate
                {
                    ConnectionId = candidate.Name,
                    DisplayName = string.IsNullOrWhiteSpace(candidate.DisplayName) ? candidate.Name : candidate.DisplayName,
                    Status = candidate.Status,
                    Owner = string.IsNullOrWhiteSpace(candidate.Owner) ? null : candidate.Owner,
                })],
            })
            .OrderBy(view => view.LogicalName, StringComparer.Ordinal)];
}

using Microsoft.Agents.Hosting.Cli.Core.Copilot;
using Microsoft.Agents.Hosting.Cli.Core.Errors;
using Microsoft.Agents.Hosting.Cli.Core.Ports;

namespace Microsoft.Agents.Hosting.Cli.Core.Operations;

/// <summary>Lists only models the runtime explicitly allows the environment to select.</summary>
public sealed class ModelListHandler(CopilotEnvironmentResolver environments, IModelCatalogPort catalog)
    : ICommandHandler<ModelListRequest, ModelListResult>
{
    /// <inheritdoc />
    public async Task<ModelListResult> HandleAsync(ModelListRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.EnvironmentId))
        {
            throw new UsageException("`msagent models list` requires --environment-id.");
        }

        var environment = await environments.ResolveAsync(request.EnvironmentId.Trim(), cancellationToken).ConfigureAwait(false);
        var models = await catalog.ListModelsAsync(environment, cancellationToken).ConfigureAwait(false);
        return new ModelListResult
        {
            EnvironmentId = environment.EnvironmentId,
            Models = [.. models.Where(model => model.IsAvailableForSelection == true)],
            UnavailableModelCount = models.Count(model => model.IsAvailableForSelection == false),
            UnknownAvailabilityModelCount = models.Count(model => model.IsAvailableForSelection is null),
        };
    }
}

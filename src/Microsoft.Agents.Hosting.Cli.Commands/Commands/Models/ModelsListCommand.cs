using Microsoft.Agents.Hosting.Cli.Commands.Common;
using Microsoft.Agents.Hosting.Cli.Commands.Groups;
using Microsoft.Agents.Hosting.Cli.Commands.Model;
using Microsoft.Agents.Hosting.Cli.Core.Operations;

namespace Microsoft.Agents.Hosting.Cli.Commands.Commands.Models;

/// <summary><c>msagent models list</c>.</summary>
[Command("list", Description = "List models the runtime allows this environment to select. CLI-authored MCS agents only.", ParentGroup = typeof(ModelsGroup), SortPriority = 10)]
public sealed class ModelsListCommand : CommandBase<ModelListRequest, ModelListResult>
{
    /// <inheritdoc />
    public override IReadOnlyList<CommandSymbol> Symbols =>
    [
        OptionCatalog.Value("--environment-id", "Environment whose selectable runtime models to list.", required: true),
    ];

    /// <inheritdoc />
    protected override ModelListRequest Bind(ICommandInput input) => new()
    {
        EnvironmentId = input.GetString("--environment-id") ?? string.Empty,
    };
}

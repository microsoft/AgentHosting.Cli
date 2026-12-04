using Microsoft.Agents.Hosting.Cli.Commands.Model;

namespace Microsoft.Agents.Hosting.Cli.Commands.Groups;

/// <summary>Runtime models for CLI-authored Copilot Studio agents.</summary>
[CommandGroup("models", Description = "Runtime models for CLI-authored Copilot Studio agents.", SortPriority = 25)]
public sealed class ModelsGroup;

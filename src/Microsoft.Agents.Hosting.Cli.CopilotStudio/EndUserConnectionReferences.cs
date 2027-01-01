using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using Microsoft.Agents.ObjectModel;
using PropertyInfo = System.Reflection.PropertyInfo;

namespace Microsoft.Agents.Hosting.Cli.CopilotStudio;

internal sealed class EndUserConnectionReferences
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ReferenceProperties = new();

    private readonly HashSet<string> _endUser = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _other = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<Guid> _otherRecords = [];

    private readonly Dictionary<Guid, string> _declaredRecords = new();

    internal bool IsEmpty => Names.Count == 0;

    internal IReadOnlySet<string> Names
    {
        get
        {
            if (!_otherRecords.All(_declaredRecords.ContainsKey))
            {
                return FrozenSet<string>.Empty;
            }

            var other = _otherRecords.Select(record => _declaredRecords[record]).Concat(_other).ToHashSet(StringComparer.OrdinalIgnoreCase);

            return _endUser.Where(name => !other.Contains(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    internal EndUserConnectionReferences Add(BotElement definition)
    {
        foreach (var element in definition.Descendants())
        {
            if (element is ConnectionReference declaration)
            {
                Declare(declaration);
                continue;
            }

            var uses = RunsWithEndUserCredentials(element) ? _endUser : _other;

            foreach (var property in ReferenceProperties.GetOrAdd(element.GetType(), ReferencePropertiesOf))
            {
                switch (property.GetValue(element))
                {
                    case ConnectionReferenceLogicalName name when !string.IsNullOrWhiteSpace(name.Value):
                        uses.Add(name.Value);
                        break;
                    case ConnectionReferenceId record when record.Value != Guid.Empty:
                        _otherRecords.Add(record.Value);
                        break;
                }
            }
        }

        return this;
    }

    internal EndUserConnectionReferences AddOtherUses(IEnumerable<string> names)
    {
        _other.UnionWith(names.Where(name => !string.IsNullOrWhiteSpace(name)));

        return this;
    }

    private void Declare(ConnectionReference declaration)
    {
        if (declaration.Id.Value != Guid.Empty && !string.IsNullOrWhiteSpace(declaration.ConnectionReferenceLogicalName.Value))
        {
            _declaredRecords[declaration.Id.Value] = declaration.ConnectionReferenceLogicalName.Value;
        }
    }

    private static PropertyInfo[] ReferencePropertiesOf(Type type) =>
        [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => (property.PropertyType == typeof(ConnectionReferenceLogicalName) || property.PropertyType == typeof(ConnectionReferenceId)) && property.GetIndexParameters().Length == 0)];

    private static bool RunsWithEndUserCredentials(BotElement element) => element switch
    {
        ConnectorToolBase tool => IsInvoker(tool.AuthMode),
        ConnectorTaskActionBase action => IsInvoker(action.ConnectionProperties?.Mode),
        InvokeConnectorAction action => IsInvoker(action.ConnectionProperties?.Mode),
        ConnectionProperties properties => properties.Parent is ConnectorTaskActionBase or InvokeConnectorAction && IsInvoker(properties.Mode),
        _ => false,
    };

    private static bool IsInvoker(ConnectionModeWrapper? mode) => mode is not null && !mode.IsUnknown() && mode.Value == ConnectionMode.Invoker;
}
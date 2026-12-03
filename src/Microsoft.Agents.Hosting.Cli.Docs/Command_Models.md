# MSAgent CLI model commands

[Back to command index](ReadMe.md)

## `msagent models list`

```text
msagent models list --environment-id <environment-id> [--json] [--non-interactive]
```

| Option | Shortcut | Meaning |
| --- | --- | --- |
| `--environment-id` | `-eid` | Required explicit environment ID. |

Lists only models that the environment's live runtime catalog explicitly marks
available for selection. This catalog applies to **CLI-authored / GitHub Copilot-harness
Copilot Studio agents**; it does not establish model availability for classic agents,
standalone workflows, or CodeAgents.

The selected profile supplies the account, tenant, cloud, and ring. Discovery supplies
the trusted Bot Management endpoint. The command uses silent token acquisition and
never changes the active profile, environment selection, agents, or model settings.
If authentication or consent is required, the command fails instead of opening sign-in.
It calls the direct API, not MCP.

Text output shows model identifiers, display names, providers, and the independent
runtime/new-agent default flags. JSON includes those fields plus reported descriptions,
policy, lifecycle, retirement, and data-retention metadata. Missing flags remain `null`,
not `false`. Neither `isEnabled` nor a retirement date overrides the runtime's
`availability.isAvailableForSelection` verdict.

Unavailable models are excluded and counted in `unavailableModelCount`. Models without
a confirmed selection verdict are also excluded, counted in
`unknownAvailabilityModelCount`, and called out in text output. The command preserves
service ordering and does not truncate or persist the catalog.

The environment must expose the runtime CLI model catalog. HTTP 404, access errors,
and malformed responses are failures, not empty model lists. There is no fallback to
legacy model settings, MCP, another route, or another environment.

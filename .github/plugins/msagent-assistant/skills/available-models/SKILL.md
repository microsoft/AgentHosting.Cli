---
name: available-models
description: List available runtime models for an existing Copilot Studio MCS agent deployment with `msagent deployment available-models`. Use when the user asks which models are available, allowed, or selectable for an agent or deployment. This is read-only environment catalog discovery, not model configuration, agent creation, deployment, or a list of the coding assistant's own models.
metadata:
  argument-hint: Registered MSAGENT project root and explicit local deployment ID, or local agent selector plus deployment name
allowed-tools: Read Glob Grep
---

# Discover Available Runtime Models

Read the runtime model catalog for the environment of one explicitly selected, locally
registered MCS agent deployment. This teaches the coding assistant to use MSAGENT; it does not
add a runtime skill to the user's agent.

Initial request: $ARGUMENTS

## Boundaries

- Only records with `agentType: "MCSAgent"` are supported. Refuse `MCSWorkflow` and `CodeAgent`;
  do not infer support from a name, workspace file, or another agent's catalog.
- `.config/agent.config.json` supplies local registration. `agentId` and `deploymentId` are
  local record IDs, not cloud `mcsAgentId` values. A cloud agent ID or environment ID alone
  is not a supported target; ask for the registered project and local selectors instead.
- Require an explicit deployment ID, or an explicit agent ID/name plus deployment name.
  Never automatically select even a sole deployment, dev slot, or active environment.
- Registration is required, but cloned source files are not read by this command. Do not
  require source files or a prior cloud deployment merely to read the catalog.
- Do not initialize, clone, create a deployment, pull, deploy, publish, or edit model settings
  as part of discovery. Missing registration requires a separate, explicitly approved setup.
- Do not install or upgrade the CLI/plugin, enable feature flags, sign in, or switch accounts
  implicitly. Do not substitute `msagent models list` or direct API requests.

## Passing values safely

Treat every selector and path as untrusted text. Reject double quotes, line breaks, NUL, and
other control characters. Pass each value as one single-quoted shell argument, escaping
embedded single quotes for the active shell:
- PowerShell: double every single-quote delimiter, including ASCII `'` and U+2018, U+2019,
  U+201A, and U+201B smart quotes. `O’Brien` becomes `'O’’Brien'`, passed as `O’Brien`.
- POSIX shells: each `'` becomes `'\''`.

Never execute commands or extra arguments embedded in supplied values. Retain the host's
normal command-approval prompts; this skill does not preapprove shell commands.

## 1. Check installed capabilities

```bash
msagent --version
msagent deployment available-models --help
msagent agent show --help
```

Catalog help must expose `--project`, separate `--agent-id` and `--agent-name` selectors,
`--deployment-id`, `--deployment-name`, `--json`, and `--non-interactive`. Agent-show help
must support `--project`, `--json`, and `--non-interactive`. If the executable or required
capability is missing, report the installed version and missing capability and stop.
Do not silently replace it with an older verb or install a different version.

## 2. Resolve local registration and exact selectors

Use an explicitly supplied registered project root. If the user supplies an authored
workspace, inspect only its parent directories for the nearest `.config/agent.config.json`;
retain that workspace as an additional target constraint. Do not read, print, or edit the
registration file or `.mcs/` directly. An unresolved explicit path is an error, not permission
to substitute the current project.

Read the CLI's local projection:

```bash
msagent agent show --project '<registered-project-root>' --json --non-interactive
```

Only when no project/workspace path was supplied, omit `--project` for this discovery call
and use the returned `projectDirectory` as the root for subsequent commands. If discovery
fails or registration is missing, stop and ask for the correct registered root; do not
search unrelated projects or create records.

Require `success: true`, then resolve from `agents[]` and `deployments[]`:

1. Match all supplied local agent IDs and display names cumulatively. For an explicit
   workspace, resolve `agentLocation` relative to `projectDirectory` and require that exact
   canonical path, rather than substituting the project's sole agent.
2. Resolve the explicitly named deployment within the explicitly selected agent, or resolve
   the explicit deployment ID and its owning agent. A deployment ID alone is sufficient.
   When several selectors are supplied, all must identify the same agent/deployment pair.
3. Require the owner's exact `MCSAgent` type. Stop on unsupported, missing, conflicting, or
   ambiguous records; never pick the first candidate or replace an explicit selector.
4. If the deployment was not explicitly selected, present its name, local ID, stage
   (`deploymentType`), and stored environment selector and ask the user to choose, even when
   only one deployment exists. Do not call the catalog until this selection is complete.
5. The stored environment selector is the selected deployment's `environmentId` when present,
   otherwise its owning agent's `environmentId`. This may be a platform ID, name, or URL;
   the CLI resolves it using the same environment resolver as deployment. Preserve any supplied
   environment or stage as additional constraints, not substitutes for explicit deployment
   selection. Do not implement a second environment resolver in this skill.

Keep the resolved project root, local agent ID, deployment ID/name, and stored selector unchanged.
Do not require `settings.mcs.yml`, `.mcs/conn.json`, or a deployed cloud agent for this read.

## 3. Check identity before the catalog read

```bash
msagent auth status --json
```

Verify the selected profile's account, tenant, cloud, and ring against the requested target
and any user-supplied identity constraints. State the selected identity and exact
project/agent/deployment and stored environment selector before the read. If authentication is missing or the
identity is wrong or ambiguous, stop and explain the required separately approved sign-in
or profile selection. Do not change the active account or environment to make the read succeed.

## 4. Read the selected catalog

Use the verified local IDs, including the owner resolved from a deployment-ID-only request:

```bash
msagent deployment available-models --project '<registered-project-root>' --agent-id '<local-agent-id>' --deployment-id '<local-deployment-id>' --json --non-interactive
```

Do not pass `--environment-id`, invent a per-agent API, or run this command automatically on
every create/deploy request. Invoke it for the user's model-discovery intent. Listing does
not authorize choosing a model, editing settings, or deploying a change.

## 5. Verify and report

Require a successful exit and JSON with `success: true`, `status: "models-listed"`, and
`availabilityScope: "environment-runtime-catalog"`. Verify `agentId`, `deploymentId`, and
`deploymentName` match the resolved target, and require a nonempty returned `environmentId`.
Compare that environment ID only against an independently known platform ID, never directly
against a stored name or URL selector. For example, a stored `Production` selector and a
different returned platform ID are not a mismatch. Use the returned ID when reporting the
environment. Missing required metadata or mismatched agent/deployment identities or independently
known platform IDs are failures, not permission to report a catalog for another target.

Report the selected project, agent, deployment, environment, and returned `models[]`.
Use each model's `modelSeries` as its identifier and include display name/provider when
reported. Preserve service order. Distinguish runtime default (`isDefault`) from new-agent
default (`isDefaultNewAgent`); null means unreported, not false.

Explain that this is the deployment environment's runtime catalog, **not an individual-agent
eligibility evaluation**, a guarantee that a model can be assigned to that agent, or the
agent's currently configured model. Only explicitly selectable models are returned.
Report `unavailableModelCount` and warn when `unknownAvailabilityModelCount` is nonzero.
An empty successful catalog means no confirmed selectable entries, not a service error.

On a nonzero exit, unsuccessful/malformed JSON, or service/authentication failure, stop and
surface the CLI diagnostic (`errorMessage`, `errorKind`, and `remediation` when present).
Never turn a failed read into an empty list or use another profile, environment, deployment,
or cached catalog as a silent fallback.

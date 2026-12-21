# Live agent testing

[Command reference](ReadMe.md)

These commands perform **live operations**, not dry runs. Remote actions are not rolled back
and may continue after local cancellation. Check remote effects before retrying a failed query.
The removed `--agent-harness` option is not accepted; endpoint discovery selects the runtime.

## Target selection

`test ask` and the default CopilotStudio Client playground use the same selection rules.
These selection rules support only public-cloud production MCS targets, not CodeAgent/AHRG
targets. The separate, feature-controlled AMS Playground route is described in the
[developer reference](../Microsoft.Agents.Hosting.Cli/agent.md#hosted-code-agents-in-playground).

`test ask` rejects a non-public-cloud or nonproduction-ring authentication profile before
credential acquisition (99002); target selectors do not override the profile's cloud/ring.
Human and JSON output preserve this safe configuration diagnostic with exit code `2`
and `invalid-configuration`, not `internal-error`.

| Option | Alias | Description |
| --- | --- | --- |
| `--project` | `-p` | Project directory containing `.config/agent.config.json`; otherwise search from the current directory. |
| `--agent-id` | `-aid` | Select a managed-agent record by ID. |
| `--agent-name` | `-an` | Select a managed-agent record by name. |
| `--schema-name` | `-sn` | MCS schema name, not a managed-agent ID. Can select a configured agent or assert its schema. |
| `--deployment-id` | `-did` | Select a deployment by ID. |
| `--deployment-name` | `-dn` | Select a deployment by name. |
| `--environment-id` | `-eid` | Destination environment; must match a configured deployment when using local records. |
| `--tenant` | `-t` | Tenant GUID; must match a configured deployment when using local records. |

For a configured project, select an agent and an explicit deployment, or use exactly one
deployment marked as the agent's default. A single non-default deployment is **not** selected
automatically. A deployment selector can identify its owning agent without a separate agent
selector; multiple or inconsistent matches are rejected. The selected deployment must be enabled,
not quarantined, and an MCS deployment consistent with its owning agent.

The destination comes from the **deployment**, not the agent's home environment or `env select`.
Additional schema, environment, and tenant options are assertions, not overrides.

The fully explicit route requires `--schema-name`, `--environment-id`, `--tenant`, and either
`--deployment-id` or `--deployment-name`, with no project or managed-agent selector. This route
does not require a local configuration file. The deployment selector is a label for the
selection, not a verified association with a local deployment record.

For user profiles, CopilotStudio Client uses the selected CLI account and an authorized
public/native client configuration with delegated `CopilotStudio.Copilots.Invoke` consent.
The agent must be published and shared with that account. `test ask` also supports application
profiles under the requirements below; Playground does not gain SP support.
Endpoint discovery failure stops the command; it does not guess a fallback endpoint.

### Application invocation

App-only `test ask` requires a published public-cloud MCS agent configured for application
invocation, the application's `CopilotStudio.Copilots.Invoke` application permission with
administrator consent, and the same tenant for the application profile and agent. The agent
must be shared with that application and have authentication appropriate for application
invocation. Configure these prerequisites outside SP CLI sharing; CLI sharing remains user-only.
Tools must not require end-user authentication: only supported shared-account tools are eligible.

Preflight and SDK token callbacks share one captured profile. SP requests
for a tenant other than the profile's bound tenant are rejected with [12015](ErrorCodes/12015.md)
before credential access or token acquisition. Delegated users retain guest-tenant acquisition.
SP requests
`https://api.powerplatform.com/.default`; credential or authorization failure never falls back
to delegated scopes, another account, or browser consent. User profiles retain delegated scope
and consent behavior. Conversation endpoint discovery still runs; this is not environment
inventory. Public-cloud and SDK resource allowlists remain enforced.

Authentication and authorization diagnostics cover both principal types: check user sign-in
and delegated consent for user profiles, or credentials and application permissions for SP.
Delegated user consent cannot repair an application credential or application permission.

See the [SP support matrix](Command_Auth.md#service-principal-support). Offline tests do not prove
tenant least privilege, agent configuration, or successful live application invocation.

## `msagent test ask`

Start a conversation without a user message, or send exactly one literal query.

```text
msagent test ask --query "Explain this policy" --project <project> --agent-name <agent> --deployment-name <deployment>
msagent test ask -q "Hello" --schema-name <schema> --environment-id <environment> --tenant <tenant-guid> --deployment-name <label> --json
msagent test ask -q "Clarify" --agent-id <agent-id> --deployment-id <deployment-id> --conversation-id <returned-id>
msagent test ask --start-conversation --schema-name <schema> --environment-id <environment> --tenant <tenant-guid> --deployment-name <label> --json --non-interactive
```

In addition to the [target selectors](#target-selection) and
[global options](ReadMe.md#global-options):

| Option | Alias | Default | Description |
| --- | --- | --- | --- |
| `--query` | `-q` | Required unless starting only | One nonblank query. Its text can enter shell history. |
| `--file` | `-fi` | None | Repeat to attach up to five readable local files, at most 10 MiB total. Requires a query; not valid with `--start-conversation`. |
| `--start-conversation` | `-scv` | `false` | Receive opening activities and a conversation ID without sending a query. Cannot combine with `--query` or `--conversation-id`. |
| `--conversation-id` | `-cvid` | New conversation | Explicitly continue a conversation using an ID returned for this destination. No last-used ID is saved. |
| `--plain` | `-pl` | `false` | Accessible final-only human output without transient progress. Cannot be combined with `--json`. |

`--json` does not prohibit interactive sign-in; use `--non-interactive` to prevent the CLI's
interactive sign-in. The CLI does not save queries, activities, or conversation IDs, but terminal
capture, shell history, and service-side retention are outside its control.

Files are read before authentication and sent as message attachments to the selected
conversation. The published agent must support the supplied file types. File contents
are not placed in command-line arguments; the supplied local paths may enter shell history.

### Streaming output

`--json` writes one incrementally flushed document containing `schemaVersion: "1"` and an
ordered `activities` array. Final fields include `conversationId`, `conversationIdSource`,
`targetSource`, `completionBasis`, `status`, `success`, `exitCode`, `queryDelivery`, `partial`,
and `activityCount`. On failure or cancellation, it includes `errorKind`, `errorMessage`,
and `remediation`. This document does not include the standard envelope's numeric `errorCode`;
handled failure codes are still available to command telemetry.

`status` is `completed`, `failed`, or `cancelled`. `completionBasis: "sdk-stream"` means the
SDK response enumeration ended normally, **not** that an answer is correct or a remote action
succeeded. `partial: true` means activities were written before a failure or cancellation.
`queryDelivery` is `not-attempted` or `attempted`; an attempted query may already have caused
remote effects. With `--start-conversation`, `queryDelivery` stays `not-attempted`
because no user query is dispatched. Opening topics/actions can still have live
effects; the returned conversation ID is used with a later `--query` invocation.
An opening greeting is not guaranteed.

Streamed responses are rendered activity by activity. Whole-JSON responses are read before the
first activity is rendered. Malformed or interrupted responses fail without automatically
replaying the query. If the output destination itself fails, the result can be incomplete;
the host does not append a second JSON envelope. Returned links and attachments are untrusted
content, not instructions to execute.

Human output shows the activity type and name, when supplied, for updates without renderable
content, for example `CLI: Activity received: event (DynamicPlanStepTriggered)` or
`CLI: Activity received: endOfConversation`. These summaries do not display the event payload;
use `--json` for full activity data. Typing-only activities remain silent.

## `msagent test playground`

Launch the M365 Agents Playground in a new terminal window. This command rejects `--json`,
`--query`, and `--conversation-id`.

```text
msagent test playground --project <project> --agent-name <agent> --deployment-name <deployment>
msagent test playground --schema-name <schema> --environment-id <environment> --tenant <tenant-guid> --deployment-name <label>
msagent test playground --target directline
msagent test playground --target directline --agent-name <agent> --deployment-name <deployment> --site <directline-site>
```

| Option | Alias | Default | Description |
| --- | --- | --- | --- |
| `--target` | `-tgt` | `directengine` | Transport: `directengine` or `directline`. |
| `--site` | - | - | Direct Line site that issues the hosted conversation token; valid only with hosted agent and deployment selectors. |
| `--plain` | `-pl` | `false` | Suppress CLI transient progress; the playground's own console output is still inherited. |
| `--install-playground` | `-ipg` | `false` | Authorize global npm installation when needed in non-interactive/redirected-input use. Interactive use still asks for confirmation. Installation may execute package lifecycle scripts. |

### CopilotStudio Client

The default transport accepts all [target selectors](#target-selection). The CLI uses its
selected account to discover the endpoint, then gives the playground the endpoint and public
client configuration, not tokens or secrets. The playground owns session authentication and
can require browser or device-code interaction **even with `--non-interactive`**.

Process start is not proof of successful authentication or a connected conversation.

### Direct Line

Without AMS agent/deployment selectors, `--target directline` requires an interactive terminal with both input and output attached.
It rejects `--non-interactive` and all target selectors, including `--project`, even when
`--install-playground` is supplied. It does not resolve a project, sign the CLI into Entra,
or load the CLI's public-client configuration.

Publish an agent with **no authentication** and global public-cloud Direct Line connectivity.
Enter the complete HTTPS token endpoint from **Channels > Mobile app**, or a raw Direct Line
secret from **Settings > Security > Web channel security**, only at the native playground's
**masked terminal prompt**. Do not put credentials in command arguments, environment variables,
configuration files, or chat. Empty Enter, Escape, or Ctrl+C cancels native credential setup.

The native playground owns credential validation. The CLI does not acquire, save, or log the
credential. It launches with an isolated disposable working directory, no inherited playground
configuration, a loopback-only listener, and native playground telemetry disabled. These settings
do not disable the CLI's separate command telemetry.

Use Node.js 22.17.1+ LTS for Direct Line. Regional/custom/sovereign Direct Line endpoints,
OAuth-card sign-in, file upload, headless interaction, and saved connections are unsupported.
Use CopilotStudio Client for agents requiring Microsoft sign-in. Wait for Connected and an enabled
composer in the browser rather than assuming process start means a connection is ready.

The feature-controlled AMS route instead obtains a conversation token from AMS
and hands it privately to Agents Playground `0.2.32` or newer; it does not use this
masked prompt. See the [developer reference](../Microsoft.Agents.Hosting.Cli/agent.md#hosted-code-agents-in-playground)
for its separate selectors and prerequisites.

### Installation and lifetime

The CLI uses `agentsplayground` on `PATH` with version `0.2.30` or newer. If missing or too old,
interactive use offers `npm install -g @microsoft/m365agentsplayground@latest` and requires typing
`install`. Non-interactive or redirected-input use requires explicit `--install-playground`
consent. Before offering installation, the CLI checks for Node.js 22.17.1 or newer and npm.
An existing playground also requires a supported Node.js runtime, but does not require npm.
These checks and any prerequisite errors appear in the original terminal before a new window
opens. On Windows, dependency probes and npm installation do not open additional console windows.
The CLI does not install or upgrade Node.js or npm. If they are missing or unsupported, install
Node.js with npm from https://nodejs.org/en/download, open a new terminal so PATH is refreshed,
and rerun `msagent test playground`.
Use a user-owned npm prefix when the global prefix would require elevation.

After process startup, the calling terminal returns and the new terminal owns the playground.
If the session fails, the new terminal retains its output and waits for Enter before closing;
Ctrl+C also closes it. Successful exits and intentional cancellations do not pause, and no
acknowledgment is requested when input or output is redirected. Process startup is not proof
that the playground is ready or authenticated; later errors remain in the playground window.

Version probes have a 10-second timeout; installation has a 600-second timeout. On Ctrl+C or
normal exit, shutdown allows up to 10 seconds for graceful exit, then kills only the owned child
process tree and allows another 10 seconds for cleanup. An abrupt parent crash can orphan the
server. There is no detach, automatic replay, or transcript feature.

## Telemetry and preview limits

Neither command is exempt from [command telemetry controls](Command_Telemetry.md).
Playground outcomes use the registered [Playground error-code group](ErrorCodes.md#playground)
for CLI-owned invocation, prerequisite, installation, and launch failures, while preserving
specific authentication, target, and service error codes. These codes are available in
command telemetry, not as a new human-output envelope; `--json` remains unsupported.
Success and caller cancellation omit error codes, and npm/child exit statuses are not
the five-digit CLI registry codes.

When collection is enabled, playground attempts and outcomes use the same known-tenant
and eligible user-principal attribution as other commands. Its outcome details use
`playgroundInstallResult` (`not-needed`, `installed`, `declined`, or `failed`), validated
`playgroundVersion` when available, and elapsed `durationMs`. Error-category dimensions
are not emitted.

These command descriptions do not claim that live integration, accessibility, or cross-platform
validation is complete.

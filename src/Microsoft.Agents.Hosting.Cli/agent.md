# Microsoft Agent Hosting CLI developer reference

This repository builds `Microsoft.Agents.Hosting.Cli`, a framework-dependent
.NET tool installed as `msagent`. The default experience supports authentication,
environment selection, Copilot Studio agents and workflows, deployment slots,
connections, and evaluations. Code-agent hosting, Azure Bot Service, identity,
and live testing are implemented behind feature controls.

**For contributors and coding agents changing the CLI:** follow the root
[CONTRIBUTING.md](../../CONTRIBUTING.md), the authoritative guide for architecture
boundaries, build/test commands, live-service safety, and documentation maintenance.
This file is a technical reference, not a second contributor policy.

**For users and coding agents using the CLI:** start with the packaged
[Readme.md](Readme.md), the [user guides](../../docs/README.md), and the
[command reference](../Microsoft.Agents.Hosting.Cli.Docs/ReadMe.md).
The [coding-agent usage guide](../../docs/agent.md) is for authoring agent projects,
not changing the CLI implementation.

## Developer documents

| Topic | Reference |
|---|---|
| Architecture, contribution rules, build, and offline tests | [CONTRIBUTING.md](../../CONTRIBUTING.md) |
| Telemetry collection, identity/privacy, routing, delivery, and counting | [Telemetry details](../../docs/developer/Telemetry.md) |
| Telemetry fields, attribution, and deploy milestones | [Telemetry data dictionary](../../docs/developer/TelemetryDataDictionary.md) |
| Scoped TypeScript comparison and fixture contracts | [Comparison](../../docs/developer/Comparison.md) |
| Live testing, Playground behavior, and validation records | [Manual testing and records](../../docs/developer/ManualTesting.md) |
| Live executable E2E harness | [E2E setup](../Microsoft.Agents.Hosting.Cli.E2E/README.md) |
| Command options and error recovery | [Command reference](../Microsoft.Agents.Hosting.Cli.Docs/ReadMe.md) and [error codes](../Microsoft.Agents.Hosting.Cli.Docs/ErrorCodes.md) |

## Configuration (host environment)

The host resolves these settings at its composition root. Core receives resolved
values or injected readers; it does not read process environment variables.

| Variable | Purpose |
|---|---|
| `AH_CLI_CLIENT_ID` | AgentHost public-client application ID. Sign-in uses the platform broker reply URL: Windows `ms-appx-web://microsoft.aad.brokerplugin/{clientId}`, macOS `msauth.com.msauth.unsignedapp://auth`, Linux `https://login.microsoftonline.com/common/oauth2/nativeclient`. |
| `AH_CLI_GRAPH_CLIENT_ID` | Consent-capable public client for identity provisioning. Defaults to Microsoft Graph Command Line Tools; it is separate from the CLI first-party client. |
| `AH_CLI_GRAPH_REDIRECT_URI` | Registered HTTP loopback redirect for a Graph client override. |
| `AH_CLI_ARM_CLIENT_ID` | Consent-capable public client for managed-identity provisioning. Defaults to the Azure CLI public client. |
| `AH_CLI_ARM_REDIRECT_URI` | Registered HTTP loopback redirect for an ARM client override. |
| `AH_CLI_CONFIG_DIR` | Override the profile/config directory, normally under `LocalApplicationData`. |
| `AH_CLI_SKIP_UPDATE_CHECK` | `true` (case-insensitive) or `1` disables version checks and notices. |
| `AH_CLI_ALLOW_UNPROTECTED_CACHE` | Allow an unprotected token cache when protected storage is unavailable. |
| `AH_CLI_FEATURES` | Semicolon-separated, case-insensitive, enable-only feature overrides; see [feature controls](#feature-controls). |
| `AH_CLI_TELEMETRY_OPTOUT` | `1`/`true` opts out, `0`/`false` requests collection; unset defers to the remembered preference and host policy. |
| `AH_CLI_AMS_ENDPOINT` | AMS control-plane endpoint for the AMS deployment routes: `agent deploy`, `agent delete`, the deployment lists of `agent show` and `agent commit list`, `deployment create`, `list`, `show`, `update`, and `delete`, and the `deployment channel` and `deployment oauth` commands. When set, calls use the direct `tenants/{tenant}/environments/{environment}` route; unset uses the ring's trusted Power Platform API endpoint. |
| `AH_CLI_AMSDP_ENDPOINT` | AMS data-plane endpoint for AMS agent reads, lists, and changes: `agent create`, `agent list --agent-type CodeAgent`, `agent show`, `agent update`, the read before `agent delete`, `agent package upload`, `agent commit list`, the agent lookup by `--agent-name`, and the agent read before `deployment create`. When set, calls use the direct `tenants/{tenant}/environments/{environment}` route; unset uses the environment's Power Platform API host. Same value rules as `AH_CLI_AMS_ENDPOINT`. |
| `NO_COLOR` | Disable colored output, like `--no-color`. |
| `CI` | Suppress progress and version checks when nonempty and not `false` or `0`. |

The CLI supports TLS 1.3 and TLS 1.2. Production HTTP clients use the shared
transport defaults; telemetry's SDK transport has its own integration boundary
described in the [telemetry reference](../../docs/developer/Telemetry.md#delivery-and-diagnostics).

`--debug` also enables local `[telemetry-routing]` stderr diagnostics on the real
collector-geography lookup: token availability, HTTP status, parsed known geography,
deadline/skip reason and collector choice. These lines exclude identifiers, tokens,
URLs and raw responses; they add no service calls or 1DS fields. Collection must
otherwise be enabled and eligible. See the telemetry reference for the trace
contract and the manual-testing guide for live capture.
Geography authentication supports exact-account silent broker/WAM renewal without
interactive or default-OS-account fallback; fixed reason stages explain an
unsupported profile, unavailable account/broker, or required interaction.
Confirmed per-environment collector decisions are cached for 24 hours in
`<config directory>/telemetry/collector-cache.json`, scoped by cloud/ring/tenant/
environment using hashed keys. Hits skip telemetry authentication and cluster
HTTP; unknown/error/timeout fallbacks are never cached. The bounded, versioned
file uses best-effort atomic replacement; it cannot bypass collection or
captured-context gates. Fixed `cache-*` stages report reuse, expiry and failures
under `--debug`. See the telemetry reference for cache validation and invalidation.

### Automatic version notices

The executable checks listed `Microsoft.Agents.Hosting.Cli` versions on nuget.org
before an eligible leaf command's first output or prompt, or before displaying
help (including bare `msagent`), writing notices to spinner-aware stderr.
It compares NuGet versions with
`ThisAssembly.AssemblyInformationalVersion` after removing `+` metadata.
It shows the highest newer stable version and a newer prerelease only when it
also exceeds the highest stable version. Suggested commands use `--global`,
with `--prerelease` for a preview; local and tool-path installations must use
their own scope. No update is executed automatically.

`Hosting/NuGetUpdateClient.cs` discovers an approved public search endpoint from
the service index and requests prereleases and SemVer 2 versions anonymously.
Discovery and body reads share a three-second deadline. There are no retries,
redirects, credential providers, custom publisher feeds, or identity calls.
Expected failures stay silent, including under `--debug`; caller cancellation
propagates.

`Hosting/UpdateCheckService.cs` caches metadata at
`<config directory>/updates/version-check.json` for 24 hours and backs failed
checks off for one hour. The cache is independent of the installed version.
Invalid, future, oversized, or expired data is refreshed rather than used for
stale notices. Writes use unique temporary files and atomic replacement without
a process lock; cache I/O is best effort.

Checks are skipped for version output, JSON, parser-rejected invocations,
navigation groups without help, CI, redirected stdout/stderr, and explicit
opt-out. Playground child processes
return before composition. `--non-interactive` alone does not suppress checks.
Direct command-host construction remains offline unless the internal update
seam is explicitly supplied. Offline tests inject HTTP handlers, temporary
directories, and a manual clock.

## Authentication profiles, clouds and environments

Authentication profiles capture the selected identity and registered cloud
coordinates. Use `auth create` to authenticate and create or replace a profile,
and `auth select` to activate a stored profile without authenticating.
`auth list`, `auth who`, and `auth status` inspect metadata without renewing
credentials. `auth login` and `auth logout` are legacy commands gated by
`LegacyAuth`, which is off by default. See the [authentication command
reference](../Microsoft.Agents.Hosting.Cli.Docs/Command_Auth.md) for credential,
storage, and lifecycle details.

Authentication has one `--cloud` selector: `Public`, `Preprod`, `Test`, `UsGov`,
`UsGovHigh`, `UsGovDod`, `China`, `UsNat`, or `UsSec`. Profile creation defaults
to `Public`; explicitly select the intended cloud when creating a sovereign or
nonproduction profile. A registered cloud does not guarantee every downstream
service route is available.

Environment targeting follows explicit command environment, compatible owned
override, profile default, then a missing-target error. `env select` updates the
selected profile's default; select the intended profile first when changing a
different profile. Foreign or incompatible overrides are not silently adopted.
See the [environment command reference](../Microsoft.Agents.Hosting.Cli.Docs/Command_Env.md).

### Application-profile targeting

The [SP support matrix](../Microsoft.Agents.Hosting.Cli.Docs/Command_Auth.md#service-principal-support)
is authoritative for supported routes and exclusions. For known IDs, ordinary supported MCS commands reuse matching
workspace/deployment/owned-profile coordinates without inventory. SP inventory, friendly-name/URL
discovery, and every `agent list` scope/type fail before credential acquisition with
[12019](../Microsoft.Agents.Hosting.Cli.Docs/ErrorCodes/12019.md), error kind `user-principal-required`,
exit code `2`, and message "This operation requires a user authentication profile". Keep these
user-principal rejections distinct from general usage code 99002; never silently switch profiles.
Telemetry geography
also skips SP. Missing Dataverse URLs require existing connected coordinates or explicit user-profile
setup, not a new URL flag, SP discovery, or manual `.mcs` repair.
User `env select` deliberately refreshes inventory even for known IDs; SP known-ID selection
remains local and identity-only. AMS-specific routes retain discovery for advertised endpoints
and are not enabled for SP.

Remote writes verify unverified Dataverse environment/tenant correspondence with
`RetrieveCurrentOrganization` once for the captured target per invocation. Deploy, workflow
activation, and publish retain that profile/target; local show/rename remains acquisition-free.
SP attribution uses checked tenant-local `oid` / `ServicePrincipal`, never a username.
Pre-bound workflows are preserved without user connection auto-selection or browser consent;
readiness/catalog/activation failures retain partial-deploy and publish-withheld semantics.

Public-cloud production `test ask` shares one captured profile across preflight and SDK token callbacks:
SP uses `https://api.powerplatform.com/.default` without delegated fallback; users retain
delegated scope/consent. Keep SDK resource restrictions and Playground's existing delegated
behavior. Application permission, sharing, supported tools, and agent authentication remain
[external prerequisites](../Microsoft.Agents.Hosting.Cli.Docs/Command_Test.md#application-invocation),
not proof supplied by offline tests.
Non-public-cloud and nonproduction-ring profiles are rejected before credential acquisition.

## Feature controls

`featureflags.json` is copied beside the CLI assembly and packed with the tool.
Only `on` enables a key, case-insensitively; missing keys and other values are
disabled. A missing or malformed file stops startup. Environment overrides do
not replace the required file; a missing-file diagnostic directs the user to
reinstall the tool.

`AH_CLI_FEATURES` is an enable-only override: listed features turn on, while
unlisted features retain their file defaults. It cannot turn a shipped-on
feature off. Names are case-insensitive, semicolon-separated, and trimmed;
unknown entries are ignored. Feature controls are rollout controls, not
authorization or security boundaries.

The source of truth is [featureflags.json](featureflags.json):

| Feature | Default | Controlled surface |
|---|---|---|
| `AmsFeatures` | `off` | CodeAgent creation and listing, `agent update`, `agent commit list`, AMS package upload, the AMS routes of `agent show`, `agent delete`, `agent deploy`, `deployment create`, `list`, `show`, `update`, and `delete`, and of the `deployment channel` and `deployment oauth` commands, `deployment channel types`, `token`, and `webhook`, and the explicitly addressed AMS Direct Line route of `test playground`. |
| `AzureBotServiceFeatures` | `off` | `abs` and resolved CodeAgent deployment routes backed by Azure Bot Service. |
| `IdentityFeatures` | `off` | The user-facing `identity` command group. |
| `LegacyAuth` | `off` | Only `auth login` and `auth logout`; profile commands and `auth status` remain available. |
| `appusersupport` | `off` | Application identity profile creation through `auth create`, including secret, certificate, DefaultAzureCredential, and federation options. Existing application profiles remain usable. |
| `LiveTestFeatures` | `on` | The `test` group: `test ask` and `test playground`. |
| `EvaluationFeatures` | `on` | `agent eval` and its `testset` subgroup. |

For an explicitly approved developer session, enable only the needed features:

```powershell
$env:AH_CLI_FEATURES = "AmsFeatures;AzureBotServiceFeatures"
```

Multiple `[RequiredFeatureFlag]` attributes are ANDed. A disabled parent removes
all descendants before help, parsing, and dispatch. Feature-controlled options
are removed too. Mixed commands enforce the resolved route immediately before
handler dispatch, so a stored CodeAgent record cannot bypass a disabled route.

`appusersupport` hides `--applicationId`, `--clientSecret`, `--certificateDiskPath`,
`--certificatePassword`, `--managedIdentity`, `--githubFederated`, and
`--azureDevOpsFederated`, including their aliases, from `auth create` help and
parsing. Direct command dispatch also rejects these options before authentication
or profile mutation. Enable it for an approved developer session with
`$env:AH_CLI_FEATURES = "appusersupport"`. Shared profile settings and user sign-in
remain available; selection, renewal, and cleanup of existing application profiles
are unchanged. Core authentication adapters remain registered and embeddable.

The shared MCS, authentication, environment, and local deployment surfaces remain
available. A bare `agent create` retains the CodeAgent route and reports AMS as
disabled; it is not silently rerouted. Use `--agent-type MCSAgent` for the
available MCS route. Identity services remain registered even when their
user-facing group is disabled because other operations can depend on them.

### Adding command or group controls

1. Add the feature to `Microsoft.Agents.Hosting.Cli.Commands/Features/FeatureName.cs`.
2. Set its shipped default in `featureflags.json`.
3. Attach `[RequiredFeatureFlag(FeatureName.YourFeature)]` to the command or
   command-group class.
4. For a route-only option, set `RequiredFeatures` on its `CommandSymbol`.
   Call `FeatureGate.RequireEnabled` after route resolution and before dispatch.
   An option that two routes share, each behind its own feature, sets
   `AnyOfFeatures` instead: it is listed when any of them is on, and each route
   still enforces its own feature at dispatch.

`CommandReflector` recursively filters cached metadata before System.CommandLine
materializes help, parser symbols, and aliases. An enabled leaf cannot bypass a
disabled ancestor. Do not maintain a second central command-path list.

Public documentation and maintenance requirements are defined in
[CONTRIBUTING.md](../../CONTRIBUTING.md#documentation-maintenance).

## AMS code agents, packages, and deployments

These routes require `AmsFeatures`. Package upload, deployment records, and
deploys are separate effects; none is a local CodeAgent build command.

### Hosted code agents in Playground

With `AmsFeatures` enabled, `test playground --target directline` accepts an
explicit AMS agent and deployment. This is separate from DirectEngine's MCS
project resolution; it never falls back to local project records.

```powershell
msagent test playground --target directline --agent-id <agent-id> --deployment-id <deployment-id> --environment-id <home-environment-id>
msagent test playground --target directline --agent-name <agent-name> --deployment-name <deployment-name> --site <direct-line-site-name> --non-interactive
```

Supply exactly one agent selector and one deployment selector. The environment
is the AMS agent's home environment and defaults to the active CLI environment.
`--site` selects an existing Direct Line site when AMS cannot select one
unambiguously. This route rejects `--project`, `--schema-name`, and `--tenant`;
the selected CLI account, cloud, and AMS environment resolution own the target.
The deployment must already have a usable Direct Line channel/site. No channel
is created and no site key is retrieved.

After tool discovery and any authorized installation, the CLI requests one
conversation token from AMS through the existing channel-token operation,
binding it to a generated `dl_` user ID. The token, conversation ID, expiry,
endpoint, and same user ID travel only through private local IPC to Playground.
They are not written to arguments, environment variables, files, CLI output,
or telemetry. The Windows pipe is restricted to the current user; Unix uses a
`0600` socket in a `0700` directory. The one-use UTF-8 JSON handoff is bounded
to 8 KiB and its endpoint is removed after use or failure.

This requires Agents Playground `0.2.32` or newer on `PATH`. Upgrade with
`npm install -g @microsoft/m365agentsplayground@latest` and verify with
`agentsplayground --version`. Other Playground routes still support `0.2.30`.

Only the global public-cloud origin `https://directline.botframework.com` is
supported. Incompatible AMS responses fail closed rather than changing the
endpoint or account. Playground starts the token-bound conversation, owns token
refresh, and enforces the bound user identity. Relaunch from the CLI for an
expired session. Startup acknowledgement confirms handoff, not a connected
browser or a successful agent exchange.

The AMS route accepts `--non-interactive` and redirected parent streams because
there is no masked credential prompt. It still opens a terminal/browser; this
is not headless chat. Missing CLI credentials must be resolved with `auth login`.
`--json`, `--query`, and `--conversation-id` remain unsupported. Without AMS
selectors, `--target directline` retains its interactive MCS credential prompt.

### AMS lifecycle routing

A command that names an agent (`--agent-id` or `--agent-name`) takes its AMS
route when the local msagent project (the current folder or `--project`) holds
no record of that agent or of the deployment named, and keeps its MCS or local
Azure Bot Service route when it does. `--environment-id` names the agent's home
environment, always selects the AMS route, and defaults to the active
environment.

```powershell
msagent agent package upload --agent-name <agent-name> --package <agent.zip>
```

Upload hashes, sizes, and uploads the exact supplied bytes without opening the
archive. Relative paths are resolved against the process working directory.
The same read-only stream is hashed, rewound, and uploaded. Operator-selected
files may be outside the repository; path normalization is not a symlink,
junction, or sandbox boundary.

The response identifies the durable Package Upload Operation and, when confirmed,
the immutable Package Revision and its commit. A non-success response with a
validated durable `Accepted` or `Failed` operation exits nonzero; JSON preserves
`partialResult.packageOperationId` and `partialResult.operationStatus`. No
revision is confirmed by that failure. Upload does not poll, retry, or create
an AMS deployment. `msagent agent commit list` lists the uploads, newest first,
with the deployments that run each.

```powershell
msagent deployment create --agent-name <agent-name> --target-environment-id <target-environment-id> --deployment-name <name> --deployment-type <dev|test|prod> --entra-id <application-id> --entra-id-type <app-reg|blueprint>
msagent deployment create --agent-name <agent-name> --target-environment-id <target-environment-id> --deployment-name <name> --deployment-type <dev|test|prod> --entra-id-type default
msagent deployment create --agent-name <agent-name> --target-environment-id <target-environment-id> --deployment-name <name> --deployment-type dev --entra-id <application-id> --entra-id-type <app-reg|blueprint> --endpoint-url <https-dev-tunnel-url>/api/messages
msagent agent deploy --agent-name <agent-name> --deployment-name <name> [--commit-id <commit>]
```

`deployment create` writes only the record, with the agent's language read
from AMS; nothing runs until `agent deploy` puts it live. With `--commit-id` (Dev and Test only) AMS deploys that
upload; without it, the requested or deployed dev endpoint when the record has
one, else the newest upload. A `default` identity takes no `--entra-id`: AMS
creates its Entra application and managed identity at the first deploy. The
first deploy of an `app-reg` or `blueprint` deployment returns the federated
identity credential once; msagent shows it, never stores it, and prints the
`az ad app federated-credential create` command that adds it to the
application (for `blueprint`, to the blueprint that created the agent identity).

```powershell
msagent deployment show --agent-name <agent-name> --deployment-name <name>
msagent deployment delete --agent-name <agent-name> --deployment-name <name>
msagent agent delete --agent-name <agent-name>
```

`deployment delete` removes a record in any state. For a live deployment it
first says what keeps running (the deployment keeps answering, and AMS keeps its
bot until `agent delete`) and asks for confirmation;
`--non-interactive` supplies consent. `agent delete` lists the deployments and
kept bots it removes, asks for the agent's name, sends one cascade delete, and
lists the hosting runtime copies and managed identity registrations that AMS
still keeps (`runtimeCopiesKept`, `ppmiRegistrationsKept`). When AMS doesn't
find the agent, `agent delete --agent-id` asks for the agent id instead of its
name (`--non-interactive` supplies consent) and sends the cascade delete without
an entity tag, which finishes what an earlier delete kept
(`agent-delete-finished`); with nothing kept, it fails with `agent-not-found`.
Kept lists that msagent cannot read fail with `invalid-ams-response`.

For current identity, deployment, channel, and OAuth command options, use the
[command reference](../Microsoft.Agents.Hosting.Cli.Docs/ReadMe.md) and command
help rather than historical examples. Live use requires the approval described
in [CONTRIBUTING.md](../../CONTRIBUTING.md#live-service-testing).

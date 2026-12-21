# Manual testing and records

Follow [CONTRIBUTING.md](../../CONTRIBUTING.md) for offline-test requirements and
approval boundaries. This guide describes current live checks and how to record
their evidence. It does not certify a platform or carry forward undated results
from older implementations.

## Approval and setup

Live runs require explicit approval for the intended account, tenant,
environment, agent, deployment, and effects. Use disposable agents and harmless
queries. Sign-in, provisioning, deployment, evaluation, and live testing are not
part of the offline test suite; they can create/delete resources, perform agent
actions, or incur charges. Enabling a feature does not grant service access or
approval.

For the executable E2E harness, use its
[setup and safety guide](../../src/Microsoft.Agents.Hosting.Cli.E2E/README.md).
Record the exact build and package being exercised. Installing or executing a
PR package requires review and approval; a downloadable artifact alone is not
authorization to run it. Do not install helpers, open authentication prompts,
or enable shipped-off features without the relevant approval.

### Service-principal evidence boundaries

Use the [SP support matrix](../../src/Microsoft.Agents.Hosting.Cli.Docs/Command_Auth.md#service-principal-support)
and [app-only invocation prerequisites](../../src/Microsoft.Agents.Hosting.Cli.Docs/Command_Test.md#application-invocation).
Offline evidence covers CLI contracts, not tenant least privilege or live service acceptance.
The approved SP design/implementation alone authorizes **no** live tenant check, deployment,
publication, query, or workflow activation.

Any separately approved SP run must identify the exact profile/application, tenant, environment,
existing coordinate source, agent/deployment, and permitted effects. Record organization-identity
verification scope and actual workflow readiness/activation and publication outcomes; a partial
deployment or withheld publish is not success. Do not fill missing URLs through SP inventory,
switch to a user implicitly, or edit generated state. Pre-bound workflow tests do not authorize
connector execution. Public-cloud app-only ask needs separately approved invocation permissions,
sharing, agent authentication, and tools usable without end-user authentication.

## Telemetry geography diagnostic capture

After approval for the intended existing account/profile, public production
cloud, tenant and environment, use a read-only, environment-scoped command.
Verify the selected profile with `auth status` first. Do not select a different
profile or sign in implicitly to make the check pass. Telemetry must already be
enabled and eligible; do not override an opt-out as part of this procedure.

From the repository root, against a freshly built Debug binary:

```powershell
dotnet run --project src\Microsoft.Agents.Hosting.Cli --no-build --no-restore -c Debug -- agent list --environment-id "<approved-environment-id>" --limit 1 --non-interactive --json --debug 2> "<local-capture-path>"
```

Replace both placeholders before running. This lists at most one cloud agent
and performs normal read-only resolution/listing plus the existing telemetry
metadata lookup (or cached collector reuse) and best-effort batch send; it does
not deploy or query an agent.
Keep stdout separate from stderr. Other existing `--debug` output may share the
capture; the bounded geography trace is identified by `[telemetry-routing]`.

| Trace | Interpretation |
|---|---|
| `captured-context-resolved`, `routing-start`, `lookup-start budgetMs=5000` | The invocation reached eligible production geography routing. |
| `cache-miss` or `cache-expired` | No reusable decision exists for the selected cloud/ring/tenant/environment; the live lookup follows only for an observed command target. A targetless profile-cache lookup stays EU. |
| `profile-environment-resolved`, then `profile-cache-lookup` | No command environment was observed. The invocation profile snapshot's bound selected/default environment is used only to read an exact cached decision; no token or geography request follows, including on a miss. |
| `profile-environment-unavailable` or `profile-environment-failed` | No eligible profile selection was available, or its optional metadata read failed; identifiers and failure details are withheld. Existing cloud/ring routing gates still apply. |
| `cache-hit collector=EU` or `Global` | A confirmed decision less than 24 hours old was reused; no telemetry token acquisition or cluster request is needed for this environment. |
| `cache-written collector=EU` or `Global` | The recognized live geography result was persisted for later invocations. |
| `cache-invalid`, `cache-read-failed`, `cache-write-failed` or `cache-cleanup-failed` | Cache validation or I/O failed; details, identifiers and paths are withheld. |
| `TokenAcquisitionStarted`, then `TokenUnavailable` | Exact-profile silent acquisition returned no token; no cluster HTTP request follows. |
| `TokenProfileUnsupported` | A workload/Azure credential profile is excluded from optional selected-user acquisition. |
| `TokenProviderUnavailable` | The owned-profile selected-token adapter is not registered. |
| `TokenAccountUnavailable` | Legacy silent acquisition could not find the exact selected cached account; another account is not substituted. |
| `TokenInteractionRequired` | Silent renewal needs explicit sign-in/consent, or an owned profile's exact cached account is absent. No UI is opened. |
| `TokenBrokerUnavailable` | The broker could not be used; there is no device-code, non-broker or default-account fallback. |
| `TokenAccountMismatch` or `TokenAcquisitionFailed` | Existing identity validation or acquisition failed; no alternate identity is attempted. |
| `TokenAvailable`, then `TokenRejected` | A token was returned but failed the existing claim validation; no HTTP request follows. |
| `RequestStarted`, `ResponseReceived httpStatus=200`, `GeographyRead` | The real cluster endpoint returned a successfully parsed nonempty `geoLongName`. |
| `geography-result geography=<recognized-value>` | The returned value matched the existing routing allowlists after normalization. |
| `geography=unrecognized` | A nonempty string was returned but was not in the routing allowlists; its raw value is intentionally withheld. |
| `GeographyMissing` or `ResponseInvalid` | A response arrived but lacked a usable property or was not valid JSON. |
| `ResponseReceived httpStatus=403`, then `lookup-failed` | The server rejected the request; status is recorded without the response body. |
| `lookup-deadline pendingStage=TokenAcquisitionStarted` | The metadata budget expired while silent token acquisition was pending. |
| `lookup-deadline pendingStage=RequestStarted` | The metadata budget expired while the cluster HTTP request was pending. |
| `lookup-skipped` or `routing-skipped` | The fixed reason identifies incomplete targeting, context mismatch or another routing gate. |
| `routing-skipped reason=profile-context-unknown collector=none` | A profile mutation in this invocation has no known replacement snapshot. Sending is suppressed rather than reusing the previous cloud/ring. |
| `routing-skipped reason=captured-profile-mismatch collector=none` | A resolved product target or active-profile inventory used a different profile identity, cloud, or ring than the attribution snapshot. The batch is suppressed before cache or geography work. A profile switch after inventory already used the attributed profile does not change the batch. |
| `routing-skipped reason=product-target-mismatch collector=none` | Captured product cloud/ring observations conflict with each other or the proposed ingestion target, even if inventory resolved no environment. Sending is suppressed rather than falling back across rings. |
| `routing-skipped reason=cloud-no-send collector=none` | The selected profile or a captured product context is sovereign. Captured sovereign work vetoes sending even if staged profile creation fails or a later product context is Public. |
| `destination collector=EU` or `Global` | This is the chosen batch destination, not evidence that the collector accepted the batch. |

Elapsed milliseconds are measured from the first trace line, not command start.
Broker/WAM profiles now use their exact-account silent renewal path rather than
being rejected before acquisition. A broker call can still exceed the unchanged
five-second budget; support does not guarantee a token or a timely response.
The enclosing flush deadline is six seconds, including resolution and sending.
For a cache check, repeat the same approved read-only command: after a
`cache-written` result, the next run should show `cache-hit` with the same collector
and no telemetry `TokenAcquisitionStarted`/`RequestStarted` for that environment.
To explicitly test the live lookup again before expiry, remove only
`<resolved config directory>/telemetry/collector-cache.json`; do not remove the
configuration directory, consent file or authentication state. This invalidates
all cached environment decisions but does not change collection preference.
If there is no routing trace, check collection preference, command suppression,
activation eligibility and whether the command reached telemetry flush. `env list`
enumerates inventory without selecting a telemetry target, and `agent show` reads
only local records, so neither demonstrates the environment-geography request.
They can reuse an exact valid cache entry for the invocation profile snapshot's
selected/default environment. With an approved local project, `agent show
--project "<approved-project-path>" --json --debug` can demonstrate
`profile-cache-lookup` followed by a hit and the matching destination. A miss or
expired entry must retain EU without `TokenAcquisitionStarted` or `RequestStarted`;
no resource `environmentId` is added merely by this routing fallback. Changing
the active profile in another process must not change this batch's attribution,
collector, or production/nonproduction ingestion identity. Profile changes
within this invocation update attribution and routing together; a sovereign
selection suppresses sending even if the persisted profile file later becomes
unreadable. Resource-only environment observations must not use the profile-cache
fallback, including when mixed with fully resolved environments.
Do not increase the budget, retry a mutation, or run a different probe to infer
that the existing path worked.

Record revision/build, selected cloud/ring, command and approved scope, observed
stage/status/geography/collector, cache hit/miss/expiry, and whether a deadline or fallback occurred.
Keep identity-bearing normal output and local captures out of source control.
Offline tests do not establish live service access, routing or 1DS ingestion.

## Live agent checks

| Command | Purpose |
|---|---|
| `msagent test ask --query <text>` | Send one live query to an explicitly selected MCS agent. |
| `msagent test playground [--target directline\|directengine]` | Launch the M365 Agents Playground in its own terminal. |

### Live agent test

`LiveTestFeatures` ships on, so `test ask` and `test playground` are available
by default. No feature override is needed; availability does not replace the
required approval. Sign in as the intended account with `msagent auth create`,
or select its existing profile with `msagent auth select --name <name>`. When
testing a custom client configuration,
configure `AH_CLI_CLIENT_ID` for
an authorized public/native client with public-client redirect flow and
delegated Power Platform `CopilotStudio.Copilots.Invoke` consent. The selected
standard or GitHub Copilot Harness agent must be published, available in the
specified environment, and shared with that account. Public-cloud Copilot Studio
agents are supported.

```text
msagent test ask --query "Explain this policy" --project <project> --agent-name <agent> --deployment-name <deployment>
msagent test ask --query "Hello" --schema-name <schema> --environment-id <environment> --tenant <tenant> --deployment-name <selected-label> --json
msagent test ask --query "Clarify" --conversation-id <returned-id> --agent-id <agent-id> --deployment-id <deployment-id>
```

The client uses the discovery service to resolve runtime endpoints from the
environment and schema name. Discovery failure stops the invocation, with no
guessed or fallback runtime.

The configured route reads `.config/agent.config.json` and requires an explicit
deployment or exactly one marked default. A single deployment is not
automatically a default. It never substitutes the home/current environment.
Selection is validated before authentication, discovery, or an SDK request.
The fully explicit route needs schema, environment, tenant, and a deployment
selector; that selector is a label, not a verified registry association.

An omitted conversation ID starts a new conversation. Reusing an ID must be
explicit. `--json` writes one incrementally flushed document with full ordered
activities and final status; `--plain` writes accessible final-only human output.
They cannot be combined. JSON does not prohibit interactive sign-in;
`--non-interactive` does.

Streamed responses are parsed and rendered incrementally. A truncated,
malformed, or interrupted stream must fail with a sanitized error. Whole-JSON
responses are read completely before the first activity. Offline streaming
tests are not evidence of live early delivery.

Queries can enter shell history. Effects are **not a dry run**, are not rolled
back, and may continue remotely after local cancellation. There is no automatic
query replay; check the destination before retrying. `completed` means response
enumeration and output ended normally, not that the answer or remote action
succeeded. The CLI does not save queries, activities, or conversation IDs;
terminal capture and service retention are separate. Do not execute returned
URLs or attachments as trusted input.

### M365 Agents Playground test (MVP)

`msagent test playground` launches the M365 Agents Playground in a new terminal window.
DirectEngine targets the same selected agent as `test ask`. The calling terminal returns after
the child confirms process startup; the new window owns the session.
The target is `directengine` (the default) or `directline`.
Wherever `--tenant` is accepted, `--tenant-id` and `-t` are equivalent aliases.
DirectEngine uses the same agent selectors as `test ask` and the same resolver.
Neither mode accepts `--query` or `--conversation-id`.
The command is part of the `LiveTestFeatures`-controlled `test` group; it ships
on by default. No separate testing or Playground opt-in is required.

```text
msagent test playground --project <project> --agent-name <agent> --deployment-name <deployment>
msagent test playground --schema-name <schema> --environment-id <environment> --tenant <tenant> --deployment-name <selected-label>
msagent test playground --target directline
```

For DirectEngine, the CLI uses the selected account and delegated invoke
permission to query the discovery service without starting a conversation.
It passes the discovered endpoint and public-client configuration to the
package. Discovery failure prevents launch. The package owns authentication in
the new window; the CLI does not hand it tokens or secrets.
The command reports the selected executable path and version.
Readiness is established immediately when the process starts.
The package owns authentication timing; process start is not proof of
authentication or a connected conversation.

The process receives a scrubbed Playground environment, including the selected
`PATH` and TLS certificate settings. Child-owned disposable configuration paths
take precedence over caller overrides.

#### Direct Line connection

Without AMS selectors, `msagent test playground --target directline` requires interactive input and
output. It rejects `--non-interactive`, including with `--install-playground`.
It rejects DirectEngine-only project, agent, schema, deployment, environment,
and tenant selectors. It does not resolve local project/deployment state, sign
the CLI into Entra ID, or load its public-client configuration.

Publish the disposable agent with **no authentication** and enable its global
public-cloud Direct Line connectivity. At the native **masked terminal prompt**,
enter a complete HTTPS token endpoint from **Channels > Mobile app**, or a raw
Direct Line secret from **Settings > Security > Web channel security**.
Never paste credentials into chat, command arguments, environment variables,
or configuration files. Enter them in the new window, not the calling terminal.
Empty Enter, Escape, or Ctrl+C cancels setup.

The native package owns credential validation and connection lifecycle. The
CLI does not acquire, save, or log the credential. It uses an isolated disposable
working directory without inherited Playground configuration. The listener stays
on `127.0.0.1`, native telemetry is disabled, and connection/recording overrides
are removed only from the child environment.

Use Node.js 22.17.1+ LTS. Regional/custom/sovereign Direct Line endpoints,
OAuth-card sign-in, file upload, headless interaction, and saved connections
are unsupported. Use DirectEngine for agents requiring Microsoft sign-in.
Wait for Connected and an enabled composer; process start is insufficient.

#### AMS-hosted code-agent connection

The separate AMS Direct Line route requires `AmsFeatures` and the published
Agents Playground `0.2.32` or newer. Use the released package, not a local
build from the upstream pull request.
See the [hosted-code-agent reference](../../src/Microsoft.Agents.Hosting.Cli/agent.md#hosted-code-agents-in-playground)
for configuration and selection rules.

For an explicitly approved disposable AMS deployment with an existing Direct
Line site, use:

```text
msagent test playground --target directline --agent-id <agent-id> --deployment-id <deployment-id> --environment-id <home-environment-id> --site <site-name>
```

The CLI obtains one token from AMS after prerequisites pass and requests a
generated user ID. It hands the token and bound conversation/user directly to
Playground through a private, single-use local pipe. No token, payload, or
locator is saved. The child acknowledges startup only after handoff; this is
not proof that Web Chat connected. There is no MCS endpoint discovery or
Playground device-code sign-in in this route. Only the global public-cloud
Direct Line origin is supported; regional/custom/sovereign responses fail
without fallback.

Check that no masked credential prompt appears, Web Chat reaches Connected,
and an approved harmless message receives an agent reply. Stop the new window
and confirm owned IPC/configuration cleanup. Do not capture tokens, activities,
terminal transcripts, or browser/network recordings. Check cancellation and
expiry using disposable sessions only; token issuance may already have occurred,
and the CLI does not replay it. Non-interactive/redirected parent streams are
accepted, but the terminal/browser workflow remains attended.

Offline IPC and fake-AMS tests do not establish service compatibility. Record
the exact CLI and Playground revisions and approved scope for each live check.

| Date | CLI revision | Playground | Scope | Result |
|---|---|---|---|---|
| 2026-12-15 | `46da999` | `0.2.31` released Windows binary | Disposable echo code agent on a test-environment AMS deployment, default Direct Line site | Web Chat reached Connected and the agent replied, but Web Chat marked the user's message "Send failed": Playground passes the token's reserved `dl_` user ID as a prop, which Web Chat replaces with a random ID. |
| 2026-12-15 | `46da999` | Local build of microsoft-365-agents-playground `3ecfa99` (Web Chat token fix), version stamped `0.2.31` | Same deployment and site | Web Chat reached Connected; messages sent without errors, each rendered as the user's, and each received the agent's echo reply. |

#### Playground installation and options

The command uses `agentsplayground` on `PATH`, backed by the global
`@microsoft/m365agentsplayground` package, version `0.2.30` or newer
(`0.2.32` or newer for AMS-hosted Direct Line).
A working installed tool does not trigger an npm probe. For a missing or old
tool, interactive use offers
`npm install -g @microsoft/m365agentsplayground@latest`. This runs lifecycle scripts
that may execute code, so consent is required.
`--non-interactive` refuses that offer unless `--install-playground` is supplied.
Before offering installation, the CLI checks for Node.js 22.17.1 or newer and npm.
Existing installations receive a Node.js check without requiring npm.
Prerequisite failures are reported before a new window opens. Windows probes
and installation do not open additional console windows.

The CLI never installs or upgrades Node.js or npm. Install them from
<https://nodejs.org/en/download>, open a new terminal to refresh `PATH`, and retry.
Use a user-owned npm prefix or version manager if a global prefix needs
elevation. The user's registry, proxy, and authentication settings stay intact.

`--plain` suppresses CLI transient progress, not the package's new-window output.
DirectEngine authentication may need user action even with `--non-interactive`;
The no-selector Direct Line prompt rejects that flag. `--json` is rejected because structured Playground
streaming is unsupported. There is no managed install store, automatic upgrade,
retry, or transcript feature.

#### Lifetime, effects, and limits

Live effects are not rolled back. Use Ctrl+C in the Playground window to stop
the session. Closing the calling terminal after startup does not stop it.
Ctrl+C in the calling terminal during hosted startup cancels pending token
delivery. The child acknowledges cancellation after cleaning up.
The child CLI owns cleanup and removal of the disposable invocation directory.
On Ctrl+C or normal exit it requests graceful shutdown, waits up to 10 seconds,
then kills only its child process tree and allows another 10 seconds for cleanup.
It never kills by process name or port; the shared browser must survive.
An abrupt child CLI crash or forced window closure can orphan the server, a
known MVP limitation.

Version probes time out after 10 seconds, installation after 600 seconds, and
terminal startup/process-start handoff after 30 seconds. These are not
authentication or conversation-readiness deadlines. Later Playground exit codes
are reported only in its own terminal.
After unexpected failure, that terminal retains output and asks for Enter to
close; Ctrl+C also exits. Successful exits and intentional cancellations do not
pause. Redirected input/output never waits for acknowledgment.

A local desktop session is required. Windows opens a console window;
macOS opens Terminal and may request automation permission. POSIX validation
must use a real desktop: Linux requires GNOME Terminal, Konsole, Xfce Terminal,
xterm, or `x-terminal-emulator` on `PATH`, or fails explicitly. Linux launches
the child directly without a shell script. SSH/headless operation is unsupported.

#### Manual validation matrix

Each row needs a revision-specific record. An unrecorded check is pending, not
passed. Do not carry pre-discovery or older-package results forward as validation
of the current launch path.

| Area | Check |
|---|---|
| DirectEngine | Exercise discovery for standard and GitHub Copilot agents, connected state, two harmless replies, and discovery failure without fallback. |
| Direct Line | Verify masked entry, cancellation, credential rejection, connection, and harmless replies; retain no credentials. |
| Tool resolution | Cover current, missing, and old packages; installation consent/refusal; Node/npm failures; registry/proxy settings; permission and network failures. |
| Command availability and output | Verify both testing commands are available without opt-in, Playground JSON rejection, plain output, and live-action warnings. |
| Terminal lifecycle | On each supported desktop OS, check input/output, survival after caller closure, startup timeout, failure acknowledgment, Ctrl+C, browser survival, and owned-process cleanup. |
| Streaming query | Verify early activity delivery, final status, malformed/truncated response, caller cancellation, sanitized errors, and no automatic replay. |

## Manual test records

Retain only records that identify the revision, environment, and checked
behavior. Earlier undated spike notes and unattributed pass statements are not
current validation evidence. No current-revision live pass is asserted by this
document.

For each approved run, record:

| Field | Required information |
|---|---|
| Build | Repository revision, PR/build URL when applicable, package ID/version/hash, and Playground version if used. |
| Platform | OS, desktop terminal, .NET runtime, and Node/npm versions where relevant. |
| Scope | Approval reference, scenario, and non-sensitive target labels; keep tenant/account identifiers out of committed records. |
| Execution | Exact sanitized commands, relevant feature overrides, exit codes, and the specific matrix checks performed. |
| Outcome | Observed result, cleanup/browser-survival result, limitations, and pending checks. |

Do not commit credentials, token caches, configuration directories, raw
conversations, or secret-bearing logs. Keep private evidence outside tracked
files and link only to appropriately controlled, sanitized records.

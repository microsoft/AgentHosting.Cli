# MSAgent CLI authentication commands

[Back to command index](ReadMe.md)

Authentication commands can display the host's [version notice](ReadMe.md#output-and-exit-codes)
before their output or sign-in prompt. This adds no auth options or token acquisition; `--json`
suppresses the notice.

## Subcommands

| Command | Description |
| --- | --- |
| [`msagent auth create`](#msagent-auth-create) | Authenticate, create or replace a profile, and activate it. |
| [`msagent auth list`](#msagent-auth-list) | List token-free metadata and transient positions. |
| [`msagent auth select`](#msagent-auth-select) | Activate a stored profile without authenticating. |
| [`msagent auth delete`](#msagent-auth-delete) | Delete one profile and its unshared owned credential state. |
| [`msagent auth name`](#msagent-auth-name) | Name a profile by index. |
| [`msagent auth clear`](#msagent-auth-clear) | Clear or repair only owned msagent state. |
| [`msagent auth who`](#msagent-auth-who) | Show selected profile, identity and environment metadata. |
| [`msagent auth status`](#msagent-auth-status) | Retained acquisition-free sign-in status contract. |

Eight commands are available by default: create, list, select, delete, name, clear, who and status.

Use `auth create` for sign-in, `auth delete` to remove one profile, or `auth clear` to reset all
owned state. `auth status` is not gated. Create defaults to `Public`; explicitly supply `--cloud`
when recreating a sovereign or nonproduction profile.

`--json` changes presentation, not interaction permission. List, select, status, who and name
never renew tokens, start credential sources, open identity UI, or unlock native storage.
No command exports tokens.
Authentication has one `--cloud` selector, not a separate `--ring` option.

## Service-principal support

Existing application profiles can be selected and used without enabling profile creation.
Creating or replacing one requires `appusersupport`, which **ships off**; see
[`auth create`](#msagent-auth-create). Authentication is not authorization: the application
must separately have access to the intended tenant, Dataverse organization, and workload APIs.

This is the support matrix for application/service-principal (SP) profiles:

| Surface | SP behavior |
| --- | --- |
| Profile metadata, selection, renewal, cleanup | Existing profiles remain usable; metadata commands do not acquire credentials. |
| Known environment ID binding | SP binds GUID, `Default-<GUID>`, and supported provider-resource IDs without inventory. ID-only binding does not supply a Dataverse URL. User `env select` intentionally refreshes inventory, including IDs. |
| Environment inventory, friendly-name/URL discovery | Unsupported; rejected before credential acquisition (12019). Use an explicit known ID for supported operations, not discovery. |
| `agent list` (every scope and agent type) | Unsupported, even with an explicit environment ID or existing coordinates. Select a user profile. Rejected with 12019 before credential acquisition or service calls; no identity fallback. |
| MCS agent / standalone workflow `init`, `show`, `pull`, local or remote `copy`, `deploy` / `--publish` | Supported with existing matching target coordinates and service authorization. Copy/deploy may establish new cloud agents or workflows. |
| MCS `deployment create` | Minimal local setup using existing matching workspace, deployment, or profile coordinates; no new URL input or repair command. |
| MCS deployment `list`, `show`, `update`, local-record-only `delete` | Local inspection, rename, or record removal; no credential acquisition. Update cannot change environment or stage. |
| Explicit `agent create` (including clone), agent/cloud deletion, sharing | User-only; SP lifecycle support does not enable these routes. |
| `agent eval` and **every** `agent eval testset` operation | User-only, including read/export commands. |
| Public-cloud production MCS `test ask` | App-only invocation with additional [application invocation prerequisites](Command_Test.md#application-invocation); no delegated fallback. Non-public/nonproduction profiles fail before credentials. |
| AMS-specific routes, Azure Bot Service, Playground | Not included in SP support. Existing feature and resource restrictions remain. |

User-principal checks reject SP with [12019](ErrorCodes/12019.md), error kind
`user-principal-required`, exit code `2`, and the shared message
"This operation requires a user authentication profile". Recovery is to explicitly select
an authorized user profile; the CLI does not fall back to another identity.
This includes every `agent list` route and environment inventory/discovery. Generic argument
and usage errors remain [99002](ErrorCodes/99002.md), with their own diagnostic messages.

### Known-target coordinates and writes

MCS operations need a trusted Dataverse organization URL as well as an environment ID.
They reuse coordinates only from a workspace, selected deployment, or owned profile binding
matching that destination. A dev workspace URL is not a promotion target's URL. Conflicting
URLs or tenant bindings fail closed; foreign selection state is not adopted.

For users, missing coordinates may be discovered. SP never enumerates environments.
If the URL is missing, use an already-connected matching workspace or existing matching
deployment/profile coordinates. Refresh missing environment metadata with an authorized
**user** profile's `env select <environment-id>` and retain matching coordinates through supported
workspace/deployment setup before returning to SP. Another profile's owned default is not adopted.
SP `env select` with an
ID alone cannot discover the URL. There is no `--dataverse-url` or repair surface; do not
hand-edit `.mcs` or other generated state. See [17002 recovery](ErrorCodes/17002.md).

Before remote writes, an unverified ID/URL mapping is checked using Dataverse
`RetrieveCurrentOrganization`, including environment and tenant identity. The result is reused
for the captured target within that invocation, not persisted as a verification cache.
Deploy, activation, and publish retain the same captured profile and target. Local show/rename
and `test ask` do not require this identity read. Ordinary supported MCS commands do not
inventory-precheck known targets, except for China user profiles that need an advertised
environment endpoint. That discovery uses the exact ID and checks recorded tenant/organization
coordinates; SP discovery remains disabled. Otherwise missing/inaccessible targets are reported
by the addressed service. User `env select` explicitly refreshes inventory. AMS-specific routes retain their
existing discovery behavior for advertised endpoints; they are not enabled for SP.

SP attribution uses a validated tenant-local token `oid` and `ObjectType: ServicePrincipal`,
not a client ID, fabricated username, or previous user. Workflow deployment preserves existing
connection bindings; it does not select user-owned connections or open browser consent for SP.
Catalog/activation failures and unresolved readiness remain warnings or partial deployment,
with publication withheld when blocked. See [workflow guidance](../../docs/Working%20with%20workflows.md#connection-references-and-deployment).

Offline verification does not establish tenant least privilege or successful live service support.

## `msagent auth create`

```text
msagent auth create [options]
```

| Option | Local shortcut | Meaning |
| --- | --- | --- |
| `--name` | `-n` | Optional case-sensitive name, 1–30 characters; not whitespace-only and no control characters. |
| `--environment` | `-env` | Default environment ID; user profiles can also discover by trusted organization URL or unambiguous display name. SP requires a known ID. |
| `--cloud` | `-ci` | `Public`, `Preprod`, `Test`, `UsGov`, `UsGovHigh`, `UsGovDod`, `China`, `UsNat`, `UsSec`; default `Public`. |
| `--tenant` | `-t` | Nonzero tenant GUID. |
| `--deviceCode` | `-dc` | Interactive device-code authentication. |
| `--username` | `-un` | Username; requires `--password`. |
| `--password` | `-pw` | ROPC password; requires `--username`. Never persisted. |
| `--applicationId` | `-id` | Nonzero application GUID for a workload method. |
| `--clientSecret` | `-cs` | Application secret. |
| `--certificateDiskPath` | `-cdp` | PFX file containing a private key. |
| `--certificatePassword` | `-cp` | PFX password; requires the certificate path. |
| `--managedIdentity` | `-mi` | Configured DefaultAzureCredential sources; not a guarantee that managed identity wins. |
| `--githubFederated` | `-ghf` | GitHub Actions workload federation. |
| `--azureDevOpsFederated` | `-adof` | Azure DevOps workload federation. |

These shortcuts are local to create. Lifecycle selector shortcuts are documented below.
The seven application-specific options from `--applicationId` through
`--azureDevOpsFederated`, including their shortcuts, require `appusersupport`
(off by default). They are absent from help and parsing while disabled, and direct
command dispatch cannot create an application identity profile without opt-in:

```powershell
$env:AH_CLI_FEATURES = "appusersupport"
```

This control gates creation/replacement only. Existing application profiles remain
available for selection, use, renewal, and cleanup. Shared settings (`--name`,
`--environment`, `--cloud`, `--tenant`) and user authentication are not gated.

Credential modes are exclusive. Client secret, certificate, and federation require explicit tenant
and application IDs. An application ID without an applicable workload method is invalid.
Names are ordinal case-sensitive and unique: `Dev` and `dev` are distinct.
Recreating a matching authenticated profile may reuse its existing name; a different profile cannot.

Without a workload method or username/password pair, create performs interactive authentication.
An explicitly interactive invocation, including device code, with `--non-interactive=true` fails
with **12007 / exit 3 before cache enumeration or authentication**; cached accounts do not bypass
this gate. Workload and ROPC methods are eligible for non-interactive use, subject to tenant policy.
ROPC cannot satisfy MFA or interactive Conditional Access and does not persist the password for
later renewal.

Broker-backed renewal resolves the profile's exact home account through its broker-enabled
cache reader; it never substitutes the machine's default OS account. If that account is no
longer available, run `msagent auth create` for the intended identity and cloud before retrying.

> Passwords, client secrets and certificate passwords passed as arguments may be visible in shell
> history or process inspection. CLI diagnostic redaction does not protect those external surfaces.
> Never include credentials, assertions or caches in logs, tickets or scripts committed to source control.

GitHub federation uses the Actions-provided `ACTIONS_ID_TOKEN_REQUEST_URL` and
`ACTIONS_ID_TOKEN_REQUEST_TOKEN`. Azure DevOps federation requires the host runtime variables
`MSAGENT_ADO_ID_TOKEN_REQUEST_URL` and `MSAGENT_ADO_ID_TOKEN_REQUEST_TOKEN`. Both request audience
`api://AzureADTokenExchange`; assertions are not persisted. Configure matching federated trust in
the explicit tenant/application. The CLI rejects redirects and does not replay a failed exchange.

DefaultAzureCredential baseline environment, workload-identity and managed-identity sources are
eligible in all interaction modes. A persisted developer-source pin (Azure CLI, PowerShell or azd)
requires interaction permission on renewal; non-interactive renewal fails before constructing the
source or launching a process. The CLI does not silently change the pinned identity.

Owned credentials, certificate passwords and caches use protected storage. Windows requires
current-user DPAPI; macOS requires usable Keychain access under the host's process-lifetime
no-prompt policy; Linux requires GIO/D-Bus and an accessible, already-unlocked Secret Service.
The CLI does not prompt to unlock stores. The optional Linux unprotected **token-cache-only**
baseline never permits plaintext credential persistence. Source PFX files remain caller-owned.
Native OS/RID operation requires separate platform validation; offline tests do not prove it.

Cloud values select immutable registered authentication and PPAPI coordinates. Sovereign
nonproduction combinations are not supported. China PPAPI uses
`https://api.powerplatform.partner.microsoftonline.cn`; unsupported derived downstream routes and
UsNat/UsSec Copilot Studio gateways fail closed. Profile creation is not proof of downstream
service support or tenant authorization.

An equal authentication identity replaces its profile while retaining its opaque ID; otherwise
creation appends a profile. Only validated/acquired state is activated. A failed precommit operation
does not replace the active profile. Cancellation after commit does not imply rollback.

### macOS broker sign-in

The default interactive `msagent auth create` flow tries the macOS broker first.
If the broker cannot be used locally, including `loopback_redirect_uri` or a broker
library that cannot load, the CLI reports the reason and uses a separate MSAL
system-browser client with an HTTP loopback redirect (`http://localhost`).
Browser sign-in does not require Company Portal, device enrollment, or the
Enterprise SSO plug-in. It requires a working default browser and permission to
listen for the local callback. The application registration must allow the loopback
redirect; changing the broker redirect URI is not the fix.

The fallback preserves the requested application, cloud, tenant, scopes, and login
hint. A successful browser sign-in creates a Browser credential profile whose
subsequent token renewal uses its private cache. Broker cancellation, service
rejection, and throttling do not trigger browser fallback; browser failure does not
automatically start device-code authentication. Silent renewal never opens a browser
or changes the stored profile's authentication method.

Your organization's authentication and device policies still apply. The existing
restriction on Microsoft corporate accounts using browser authentication is
unchanged. Accounts that require the broker need a working broker configuration;
see the [MSAL.NET macOS broker prerequisites](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/macos-broker-dotnet-sdk#enabling-the-macos-broker)
and [Enterprise SSO configuration](https://learn.microsoft.com/en-us/intune/device-configuration/templates/configure-enterprise-sso-plugin-macos#create-a-single-sign-on-app-extension-configuration-policy).

Use `msagent auth create --deviceCode` only when your organization's policy permits
device-code authentication. [Microsoft Entra security defaults block device-code flow](https://learn.microsoft.com/en-us/entra/fundamentals/security-defaults#block-device-code-flow).
If it is blocked, resolve the broker configuration with your administrator rather
than disabling security defaults. Username/password authentication is not a
replacement for broker setup when MFA or interactive Conditional Access is required.

## `msagent auth list`

```text
msagent auth list [--json]
```

Lists safe profile/name/cloud/principal/default metadata, an active marker, and **1-based transient**
positions. Rerun list before using an index after creation or deletion; positions are not persistent IDs.

Human-readable output is an aligned table with `Index`, `Active`, `Name`, `User/AppId`, `Cloud`,
`Tenant`, `Type`, and `Endpoint` columns. `Active` uses `*` for the selected profile. `User/AppId`
shows the application ID for non-user profiles without an account name. `Tenant` shows the full
stored profile tenant ID, or `(none)` when missing, not the default environment's tenant.

`Type` uses authentication-method labels, such as `User`, `OperatingSystem`,
`Application`, `AppCertificate`, and `AzureIdentity`. `Endpoint` is the profile's Power Platform API
URL, not a Dataverse URL. `--json` keeps the existing metadata fields unchanged.

## `msagent auth select`

```text
msagent auth select --index <position>
msagent auth select --name <case-sensitive-name>
msagent auth select
```

Use `-i` for `--index` and `-n` for `--name`.

Supply exactly one selector, or omit both to use the metadata-only picker when interaction is
allowed. There is no implicit first-profile selection. Without selectors in non-interactive mode,
the command fails with 12007 / exit 3. Selection does not authenticate or change the profile's cloud.

Picker rows show the profile name, user/application identity, cloud, and full tenant ID so the
same account in different tenants can be distinguished. Missing tenant metadata is shown as
`(none)` without authentication. Like list, the picker uses the application ID for non-user
profiles without an account name. Profile confirmations and deletion recovery summaries also
include tenant IDs.

## `msagent auth delete`

```text
msagent auth delete --index <position>
msagent auth delete --name <case-sensitive-name>
```

Use `-i` for `--index` and `-n` for `--name`.

Exactly one selector is required. Inactive deletion leaves the active selection unchanged. Active
deletion reports the first persisted remaining Universal-kind fallback, or no active profile if none
remains. No authentication occurs. Cleanup removes only unshared msagent-owned credential/cache
state, never PAC/Azure/broker accounts or source certificates.

## `msagent auth name`

```text
msagent auth name --index <position> --name <new-name>
```

Use `-i` for `--index` and `-n` for `--name`.

Both options are required. Names contain 1–30 characters and are case-sensitive unique.
Names must not be whitespace-only or contain control characters.
Renaming an inactive profile does not activate it.

## `msagent auth clear`

```text
msagent auth clear
```

Repairs even corrupt profile metadata and clears owned msagent profiles, environment overrides,
credentials and caches. It never clears shared PAC/Azure/broker state or source PFX files.
If owned cleanup is incomplete, safe durable-state guidance is reported and cleanup can be retried
after restoring storage access or waiting for in-flight owned reference use to finish.

## `msagent auth who`

```text
msagent auth who [--json]
```

Shows selected profile/identity metadata and the effective stored environment binding without
token acquisition. Target precedence is explicit command environment, compatible owned override,
profile default, then a missing-target error. `env select` updates the selected profile's default.
Foreign or incompatible selection state is not silently reused.

## `msagent auth status`

```text
msagent auth status [--json]
```

Retains the existing `signed-in`, `signed-out`, or `stale` status shape and environment metadata.
Only the selected profile's applicable private nonbroker user cache is inspected. Broker,
application and DefaultAzureCredential status do not enumerate external credentials.
Signed-in status does not prove token freshness or downstream service access.

## Cancellation and partial operations

Caller cancellation returns **130**. Text guidance is on stderr; JSON is a single failure envelope
on stdout. Recognized partial state reports `metadataCommitted`, `cleanupIncomplete`, safe profile
metadata when available, and recovery guidance. Primary noncancel failures retain their original
numeric error and exit code. A precommit cancellation is not a commit; a postcommit cancellation
is not a rollback. Inspect `auth list`/`auth who` before another mutation, and retry owned cleanup
with `auth clear` only when clearing the retained state is intended.
Committed deletion also reports `profileDeleted` and the safe `activeProfile` snapshot when one
remains; the deleted profile is no longer active. This describes the selection at deletion commit,
not later selections by another invocation.

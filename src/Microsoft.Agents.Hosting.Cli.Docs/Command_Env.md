# MSAgent CLI environment commands

[Back to command index](ReadMe.md)

## Subcommands

| Command | Description |
| --- | --- |
| [`msagent env list`](#msagent-env-list) | List environments available to the signed-in account. |
| [`msagent env select`](#msagent-env-select) | Select the active environment used by later commands. |

Both commands require a selected CLI profile. `list` queries the live Power Platform API
inventory; `select` also queries inventory for user profiles, including known IDs, to refresh
metadata. SP known-ID selection uses local identity-only resolution instead. They never open identity UI, even without
`--non-interactive`. If sign-in or consent is required, run `msagent auth create` separately
for the intended account and cloud.
User inventory access requires the Power Platform API delegated permission `PowerApps.Environments.Read`;
SP inventory/discovery is unsupported and fails before credential acquisition with
[12019](ErrorCodes/12019.md): "This operation requires a user authentication profile".
See the [service-principal support matrix](Command_Auth.md#service-principal-support).

The selected profile's registered cloud selects the API endpoint and compatible owned selection
state. These commands have no `--cloud` or separate authentication `--ring` option. Create/select
the intended cloud profile first with `msagent auth create` and `msagent auth select`. Registered
authentication coordinates do not guarantee every sovereign downstream service route is available.

## `msagent env list`

Lists the Power Platform environments available to the signed-in account and identifies the active
selection.

```text
msagent env list
```

This command has no command-specific arguments or options.

The result status is `listed`; entries include environment ID, display name, tenant ID, API
endpoint, and active-selection marker. An inventory endpoint must pass the CLI's trusted
Power Platform host checks; an untrusted endpoint fails the listing rather than becoming a target.
Listing does not change the active selection.

## `msagent env select`

Persists the selected profile's default environment and a compatible owned override for later commands.

```text
msagent env select <environment-id>
```

| Argument | Value | Required | Description |
| --- | --- | --- | --- |
| `environment-id` | String | Yes | Environment ID to make active. It must identify an environment available to the signed-in account. |

The ID is trimmed and compared case-insensitively; a display name is not a selector.
For user profiles, selection refreshes metadata from inventory, including for known IDs.
For SP, known GUID, `Default-<GUID>`, and supported provider-resource IDs are bound locally
without inventory.
Selection requires a known tenant matching the captured profile and a trusted API endpoint.
An unknown tenant or tenant mismatch is rejected without replacing the existing selection.
SP known IDs need not appear in inventory; the addressed service reports missing or inaccessible
targets when subsequently used. Ordinary supported MCS commands also skip inventory for known
targets, except that a China user must discover an exact ID when no advertised environment
endpoint is recorded. The result must agree with matching recorded tenant and Dataverse
coordinates. A known ID is never matched against another environment's display name.
SP discovery remains disabled; user `env select` deliberately remains an explicit refresh path.

Matching owned stored coordinates can be reused. SP ID-only selection does not discover a
Dataverse URL or prove access. MCS operations that require a missing URL fail with
[17002](ErrorCodes/17002.md); refresh metadata with an authorized user profile's `env select` or use existing
matching workspace/deployment/profile coordinates, not SP inventory or manual generated-state edits.

The result status is `selected` and includes environment ID, display name, tenant ID, API endpoint,
and selection timestamp. This persists local targeting state; it does not modify the cloud
environment or grant permissions. Target precedence is an explicit command environment, a compatible
owned override, the profile default, then a missing-target error. An explicit target on another
command does not change this persisted selection.

`msagent auth status` and `msagent auth who` show the stored binding. Incompatible or foreign overrides
are not silently reused. To change another profile's default, first select it with `msagent auth select`,
then run `msagent env select`. `auth clear` clears owned state; shared tool selections are not adopted.

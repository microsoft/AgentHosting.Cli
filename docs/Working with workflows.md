# Working with workflows

> **Note:** The CLI supports attached agent workflows and standalone workflows.
> Use `--agent-type MCSWorkflow` for a standalone flow. Attached versus standalone
> describes ownership and lifecycle, not whether designer metadata is present.

A quick-reference guide for how a Copilot Studio **workflow** component should be
authored on disk when working with `msagent`. Start with the installed CLI's
workflow scaffold and preserve its metadata. For a checked-in designer-compatible
definition, see the [workflow fixture](../src/Microsoft.Agents.Hosting.Cli.E2E/fixtures/MCSWorkflow/workflows/WFHook2-36af9d18-cdab-eb87-8bdb-e11ba6806e75/workflow.json)
and its [metadata](../src/Microsoft.Agents.Hosting.Cli.E2E/fixtures/MCSWorkflow/workflows/WFHook2-36af9d18-cdab-eb87-8bdb-e11ba6806e75/metadata.yml).
These fixtures are implementation examples, not authorization to deploy or run
the E2E harness.

## The two shapes

Both are the same kind of thing under the hood — a modern cloud flow
(`modernFlowType: 1` in `metadata.yml`) — and both deploy, activate, and run via
`msagent`. The difference is what's inside `triggers.manual.metadata` (and the
accompanying `metadata.nodeId` on each action) in `workflow.json`:

- **Designer-authored (the one to produce)** — the full shape, as if the workflow
  had been built in the classic visual workflow designer in the maker portal.
  `triggers.manual.metadata.associatedData.graph` contains a `nodes` array (every
  action's id, type, canvas x/y `position`, and a `data.config` that mirrors the
  action's connector/operation schema), an `edges` array wiring the nodes together,
  and a sibling `associatedData.nodeActionMapping` linking node ids back to the `actions` block by name.
  Each action in `actions` also carries a `metadata.nodeId` pointing back to its
  graph node, and the flow's top-level `metadata.telemetryMetadata.creationSource`
  is set to `WorkflowDesigner`. This is the shape to author — it's what keeps the
  workflow fully editable and correctly laid out if/when a human opens it in the
  visual designer. The linked fixture demonstrates this structure.
- **CLI-native (lean, no graph)** — `triggers.manual.metadata` is just
  `{"flowSystemMetadata": {"flowKind": "Stateful"}}`, with no graph, no node
  duplication, and no `nodeActionMapping`. Smaller file, but it skips the
  information the visual designer and tooling expect to see.

## What to produce

When authoring or regenerating a workflow by hand (or via a coding agent), **always
build the full designer-authored shape**, including:

- `triggers.manual.metadata.associatedData.graph.nodes` — one node per action/trigger
  step, each with a stable `id`, `type` (`start`, `connector`, `builtinFunction`,
  etc.), `version`, canvas `position` (`x`/`y`), and a `data.config` that matches the
  corresponding action's inputs/operation.
- `graph.edges` — connects node ids in execution order, using `sourceHandle`/
  `targetHandle` of `output`/`input` where a node has multiple connections.
- `associatedData.nodeActionMapping` — a sibling of `associatedData.graph`, mapping
  each non-trigger node id to the action name(s) in `actions` that it represents.
- `graph.connectionReferences` — mirrors the top-level `properties.connectionReferences`
  entry for any connector used.
- Each entry in `actions` — add `metadata: { description, nodeId }`, where `nodeId`
  matches the node id from the graph.
- Top-level `definition.metadata.telemetryMetadata` — set
  `{ "creationSource": "WorkflowDesigner", "modifiedSources": "WorkflowDesigner" }`.

Compare edits against the linked fixture and your generated scaffold. Do not copy
another workflow's identity or assume that `modernFlowType` selects the designer
generation. Keep graph nodes, executable actions, schemas, and workflow-tool
input/output names consistent.

## Connection references and deployment

The workflow must name the intended connection reference in both its definition
and metadata. A reference does **not** have to be new: an existing reference for
the same connector can be reused in the target environment.

The binding/consent setup below uses a user profile. Supported SP lifecycle operations reuse
existing matching target coordinates and preserve pre-bound references; they never select
user-owned connections or open browser consent. Eligible workflows may activate where authorized,
but unreadable catalogs, missing bindings, and denied activation remain warnings/blockers or
partial deployment. Publication stays withheld when readiness is blocked. See the
[SP support matrix](../src/Microsoft.Agents.Hosting.Cli.Docs/Command_Auth.md#service-principal-support).

1. Back up or commit the authored workflow and tool files before connection or
   deployment operations.
2. Inspect `msagent deployment connection list --project <project> --agent-id <id>
   --deployment-name <deployment> --json`. Do not assume an available connection
   has already been bound to every reference.
3. If a reference needs binding, use the exact approved reference and connection:

   ```text
   msagent deployment connection update --project <project> --agent-id <id> --deployment-name <deployment> --connection-reference <logical-name> --connection-id <connection-id> --json --non-interactive
   ```

   Binding can run before the workflow's first successful deploy. If the command
   reports saved bindings but failed workflow activation, do not treat that as a
   ready workflow; inspect the diagnostic and retry deployment after resolving it.
4. Run `msagent agent deploy --project <project> --agent-id <id> --deployment-name
   <deployment>` to save the agent draft, then inspect connection and workflow
   readiness again. Verify authored files remain present and independently read
   back the deployed workflow.

On CLI `0.2.52-beta`, a fresh reference named only in the workflow did not
automatically become bound during the first push, even with an owned connection
available. The push returned `deploy-incomplete` with a missing-workflow
dependency error. Binding that exact reference and retrying the draft deploy
succeeded. Do not treat “deploy first, bind only after success” as a universal
requirement, or a duplicate-key error from older testing as inevitable.

Only use `deployment connection add` when a new reference is actually needed.
Stop rather than guessing between ambiguous connection candidates. These draft
deployment checks do not authorize connector execution or agent publication.

## Standalone workflows (`--agent-type MCSWorkflow`)

A standalone workflow is a cloud flow registered on its own, not as a component of an agent.

### Mandatory pre-deployment validation

Every standalone workflow deploy first calls the target environment's FlowRP
`checkFlowAlerts?agentValidations=true&api-version=2024-10-01` endpoint.
Validation happens before connection-reference provisioning, workflow upload,
activation, state-cache invalidation, and deployment-history updates, including
draft deploys and deploys using `--overwrite`. There is no bypass flag. Regular
agent deployments and their attached workflows are unchanged.

The request contains the complete `properties.definition`, including trigger
designer graphs and `nodeActionMapping`, rather than the enclosing client-data
document. Source-environment connection IDs are removed using the same Sync
normalization as upload. The checker reads the intended local definition, not the
last saved remote definition. A first deployment uses the `flows/new` validation
route without creating a placeholder workflow. Existing flows use their workflow ID.
The CLI never applies returned repairs, provisions connections during validation,
or strips designer metadata to pass a check.

The adapter supports public-cloud Production, PreProd, and Test routing using the
deployment's captured user profile, tenant, ring, and environment. Validation uses
the tested Azure CLI public application (`04b07795-8ddb-461a-bbee-02f9e1bf7b46`),
resource `https://service.powerapps.com`, and exact scope
`https://service.powerapps.com/.default`. The CLI's main application and other
resource scopes are unchanged.

Explicitly prepare an owned user profile before deploying:

```powershell
msagent auth create --name WorkflowDev --tenant <tenant-guid> --environment <environment-id> --deviceCode --workflowValidation
```

Sign in as the same intended user for both application prompts. Validation
credentials stay in that profile's private cache; the CLI does not use Azure CLI's
account or cache. Legacy profiles must be recreated with this setup.
Password and workload profiles are not supported for workflow validation.
Token acquisition during deploy is always silent, even in an interactive terminal;
missing consent requires repeating explicit setup, not an automatic sign-in.

An HTTP success status is not a validity verdict. Nonempty `errors` stop deployment
with error `14053`; backend warnings appear in the deployment result. Unavailable
validation, non-success HTTP responses, timeouts, or missing/malformed `errors`
and `warnings` arrays stop deployment with error `14054`. Authentication failures
retain their normal authentication errors. This check does not execute the
workflow or its connectors, and it does not establish runtime correctness.

Local workflow files are rechecked after validation; edits made while it is
pending require a retry. Validation and upload are separate operations, not an
atomic transaction. Avoid editing project files or target bindings during deploy.

**Studio graph compilation is a separate boundary.** A shallow executable definition
can accompany a designer graph whose terminating guards and later loops compile
to deeper nesting. The checker response does not attest that Studio recompiled
that graph. For graph-bearing definitions, deployment output therefore explicitly
warns that Studio designer-graph recompilation was not verified, even if FlowRP
accepted the executable definition and activation succeeded. The CLI does not
silently flatten the graph or remove validation guards.

A validation-only service experiment caught a nesting violation with
`checkFlowAlerts` using `api-version=2024-10-01`: HTTP 200 contained a
`DefinitionValidation` error naming an action at level 9, above the limit of 8.
Controlled validation-only experiments used this authentication contract with both
an existing flow and `flows/new`, including a newly authored nested definition.
They establish the service contract, not live verification of the revised CLI
integration or rejection of a shallow-definition/deep-graph mismatch.
The CLI has no local workflow compiler or nesting-limit heuristic; FlowRP alone
decides executable-definition validity.

### Creating and deploying

The create/clone and list examples require a user profile. SP supports init,
pull, copy, and minimal existing-coordinate deployment setup, but not explicit
create/clone/delete or any `agent list` scope. Standalone workflow deploy/publish
requires the user profile described above for validation. Source state and `--publish`
can request real activation; SP support does not grant authorization or imply live validation.

```text
msagent agent create --agent-type MCSWorkflow --agent-name <name> --project <project>
msagent deployment create --project <project> --deployment-name develop --deployment-type dev
msagent agent deploy --project <project> --deployment-name develop
```

Clone an existing flow into a separate empty project instead when needed:

```text
msagent agent create --agent-type MCSWorkflow --mcs-clone-workflow-id <id> --project <project> [--mcs-clone-environment-id <source>]
```

Cloning already creates a `develop` deployment record. Inspect
`msagent deployment list --project <project>` before creating another.
Other standalone operations include:

```text
msagent agent deploy --deployment-name <name> [--publish] [--overwrite]
msagent agent pull --deployment-name <name> [--overwrite]
msagent agent list --agent-type MCSWorkflow [--filter <text>] [--tenant-wide]
```

`--publish` requests activation, but source state can also request activation.
Unbound connections can prevent readiness. Standalone deploy replaces the target
workflow by ID; `--overwrite` does not add a separate drift guard on that route.
Review the target, connections, and activation effects before deploying.

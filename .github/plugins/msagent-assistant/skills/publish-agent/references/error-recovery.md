# Publication failure recovery

Read only after a command or result verification fails.
With `--json`, use `errorMessage`, `errorKind`, `remediation`, and `partialResult` when present.
Treat `partialResult` as authoritative for side effects completed before the failure: summarize its
authoritative partial side effects and do not infer that an omitted top-level success result means
that nothing changed.

| Failure | Action |
|---|---|
| Exit code 3 / not signed in | With consent, run `msagent auth login`, wait for completion, then repeat target resolution and confirmation before retrying once. |
| Config, agent, or deployment not found/ambiguous | Re-run `agent show`, present exact local records, and ask the user to choose. Never guess. |
| Pull merge conflict | Surface every conflict and stop before deploy or publish. |
| `workspace-disconnected` on the pre-publish pull | Re-read `agent show` and confirm step 6's promote-only checks before skipping the pull and continuing with step 7, which needs neither `--retarget` nor a deploy to the dev deployment, under step 5's publication confirmation. Otherwise stop and report the connection mismatch. Do not repair metadata manually. Ask before restarting the sequence after this failed pull. |
| `push-conflicts-require-pull` after a successful pull | Explain that the target changed again and ask before restarting the full sequence. Never add `--overwrite` automatically. |
| `publish-withheld-incomplete-push` | Use `partialResult` when present as the authoritative record of pushed content, activated workflows, and related component changes. Report that the agent itself was not published. Eligible workflows or related components may already have changed; surface every workflow/component warning returned by the CLI. Follow the remediation, then ask before rerunning with `--publish`. |
| `publish-failed-after-push` | Use `partialResult` when present as the authoritative record of completed push side effects. Report that publish failed and do not claim the agent is live; follow the CLI remediation or use the portal. |
| `custom-connector-push-failed` | Use `partialResult` as the authoritative record of what the deploy pushed. Report that the deployment was recorded, each named custom connector did not reach the environment, and the agent itself was not published. Surface every connector reason and every warning `partialResult` lists. Never add `--overwrite` automatically: for a connector that changed in the cloud, follow the pull guidance, and for one that already exists, ask whether to replace the cloud copy. Ask before rerunning with `--publish`. |
| `deploy-incomplete` | Surface the failed stage and remediation. Do not claim the deployment was recorded or published. |
| `promote-renamed-agent` (14051) | Copilot Studio created the agent in the deployment's environment under another schema name, so the deploy deleted it and stopped before recording, pushing, or publishing anything. If the message says the agent could not be deleted, report the agent ID it names so the user can delete it in Copilot Studio. Rerun with `--retarget` only after the user accepts that the workspace then moves to that environment and takes the new schema name, then reconfirm publish. |
| Explicit overwrite request | Explain what remote content could be replaced. Add `--overwrite` only after the user accepts that risk for the exact deployment, then reconfirm publish. |
| Configuration is locked | Wait for the other MSAGENT command to finish, then retry only with the user's approval. |

Never bypass the documented MSAGENT publish workflow: this skill preserves the selected deployment's
push-before-publish semantics and local records.

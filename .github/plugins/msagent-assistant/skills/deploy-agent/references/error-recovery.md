# Push failure recovery

Read only after a command or result verification fails. Surface the structured error and any
`partialResult`, including cloud changes already made.

| Failure | Action |
|---|---|
| Exit code 3 / not signed in | With consent, run `msagent auth login`, wait for completion, then restart the pull-then-deploy sequence once. |
| Config, agent, or deployment not found/ambiguous | Re-run `agent show`, present exact local records, and ask the user to choose. Never guess. |
| Pull merge conflict | Surface every conflict and stop. Never deploy until the local merge is resolved. |
| `workspace-disconnected` on the pre-push pull | Re-read `agent show` and confirm step 6's never-connected predicate before skipping the pull and using step 7's deploy to create the cloud agent, or its promote-only checks before skipping the pull and continuing with step 7's confirmed deploy, which needs neither `--retarget` nor a deploy to the dev deployment. Otherwise stop and report the connection mismatch. Do not repair metadata manually. Ask before restarting the sequence after this failed pull. |
| `push-conflicts-require-pull` after a successful pull | Explain that the target changed again and ask before restarting the full sequence. Do not add `--overwrite` automatically. |
| Unverified existing target or explicit overwrite request | Explain what remote content could be replaced. Add `--overwrite` only after the user explicitly accepts that risk for the exact deployment. |
| `deploy-incomplete` | Surface what stage failed and the remediation. Do not claim the deployment was recorded or published. |
| `custom-connector-push-failed` | Use `partialResult` as the authoritative record of what the deploy pushed. Report that the deployment was recorded, each named custom connector did not reach the environment, and nothing was published. Surface every connector reason and every warning `partialResult` lists. Never add `--overwrite` automatically: for a connector that changed in the cloud, follow the pull guidance, and for one that already exists, ask whether to replace the cloud copy. Ask before re-running the deploy. |
| `deploy-recorded-nowhere` | Report that cloud content was updated but local deployment state was not; follow the CLI remediation exactly. |
| `promote-renamed-agent` (14051) | Copilot Studio created the agent in the deployment's environment under another schema name, so the deploy deleted it and stopped before recording or pushing anything. If the message says the agent could not be deleted, report the agent ID it names so the user can delete it in Copilot Studio. Rerun with `--retarget` only after the user accepts that the workspace then moves to that environment and takes the new schema name. |
| Configuration is locked | Wait for the other MSAGENT command to finish, then retry only with the user's approval. |

Never add `--publish`. After recovery, preserve step 6's skip checks and connected-agent
pull-before-deploy sequence.

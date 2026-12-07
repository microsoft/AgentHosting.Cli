const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");

const root = path.resolve(__dirname, "..", "..");
const read = (file) => fs.readFileSync(path.join(root, file), "utf8").replace(/\s+/g, " ");
const skillPath = path.join(root, "skills", "available-models", "SKILL.md");

test("management routes model discovery before authentication without taking over the catalog read", () => {
  const manager = read("agents/copilot-studio-manage.md");
  const route = manager.indexOf("`msagent-assistant:available-models`");
  assert.ok(route > manager.indexOf("Select the workflow before authentication"));
  assert.ok(route < manager.indexOf("Authenticate only for listing here"));
  assert.match(manager, /available, allowed, or selectable runtime models/);
  assert.match(manager, /do not pre-run authentication or cloud-agent listing/);
  assert.match(manager, /missing skill rather than substituting commands/);
  assert.doesNotMatch(manager, /msagent deployment available-models/);
});

test("model discovery preserves explicit local targets instead of creating or defaulting them", () => {
  const skill = read("skills/available-models/SKILL.md");
  assert.match(skill, /Refuse `MCSWorkflow` and `CodeAgent`/);
  assert.match(skill, /not cloud `mcsAgentId` values/);
  assert.match(skill, /Never automatically select even a sole deployment, dev slot, or active environment/);
  assert.match(skill, /A deployment ID alone is sufficient/);
  assert.match(skill, /all must identify the same agent\/deployment pair/);
  assert.match(skill, /require that exact canonical path, rather than substituting the project's sole agent/);
  assert.match(skill, /unresolved explicit path is an error/);
  assert.match(skill, /Missing registration requires a separate, explicitly approved setup/);
  assert.match(skill, /Do not require `settings\.mcs\.yml`, `\.mcs\/conn\.json`, or a deployed cloud agent/);
  assert.match(skill, /Do not change the active account or environment/);
});

test("the skill's executable templates are read-only and the catalog route is non-interactive", () => {
  const text = fs.readFileSync(skillPath, "utf8");
  assert.match(text, /^allowed-tools: Read Glob Grep$/m);
  assert.match(read("skills/available-models/SKILL.md"), /Retain the host's normal command-approval prompts/);
  const commands = [...text.matchAll(/^msagent .+$/gm)].map(([command]) => command.trim());
  for (const command of commands) {
    assert.match(command, /^msagent (?:--version$|deployment available-models\b|agent show\b|auth status\b)/);
    if (!command.endsWith("--help") && !command.endsWith("--version")) {
      assert.match(command, /--json\b/);
    }
  }
  const catalog = commands.find((command) =>
    command.startsWith("msagent deployment available-models ") && !command.endsWith("--help"));
  assert.ok(catalog);
  assert.match(catalog, /--project '<registered-project-root>'/);
  assert.match(catalog, /--agent-id '<local-agent-id>' --deployment-id '<local-deployment-id>'/);
  assert.match(catalog, /--json --non-interactive$/);
  assert.doesNotMatch(catalog, /--environment-id/);
});

test("model discovery escapes every PowerShell single-quote delimiter", () => {
  const skill = read("skills/available-models/SKILL.md");
  assert.match(skill, /PowerShell: double every single-quote delimiter, including ASCII `'`/);
  for (const codePoint of ["U+2018", "U+2019", "U+201A", "U+201B"]) {
    assert.ok(skill.includes(codePoint));
  }
  assert.ok(skill.includes("'O\u2019\u2019Brien'"));
  assert.match(skill, /POSIX shells: each `'` becomes/);
});

test("catalog reporting verifies identity and distinguishes environment scope, defaults and failures", () => {
  const skill = read("skills/available-models/SKILL.md");
  assert.match(skill, /successful exit and JSON with `success: true`, `status: "models-listed"`/);
  assert.match(skill, /`availabilityScope: "environment-runtime-catalog"`/);
  assert.match(skill, /Verify `agentId`, `deploymentId`, and `deploymentName` match/);
  assert.match(skill, /require a nonempty returned `environmentId`/);
  assert.match(skill, /only against an independently known platform ID, never directly against a stored name or URL selector/);
  assert.match(skill, /stored `Production` selector and a different returned platform ID are not a mismatch/);
  assert.match(skill, /Use the returned ID when reporting the environment/);
  assert.match(skill, /mismatched agent\/deployment identities or independently known platform IDs are failures/);
  assert.match(skill, /not an individual-agent eligibility evaluation/);
  assert.match(skill, /runtime default \(`isDefault`\) from new-agent default \(`isDefaultNewAgent`\)/);
  assert.match(skill, /null means unreported, not false/);
  assert.match(skill, /warn when `unknownAvailabilityModelCount` is nonzero/);
  assert.match(skill, /Never turn a failed read into an empty list/);
  assert.match(skill, /Listing does not authorize choosing a model, editing settings, or deploying a change/);
});

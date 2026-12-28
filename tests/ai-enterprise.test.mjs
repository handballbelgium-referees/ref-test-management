import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { createHash } from "node:crypto";
import { validate, recommend, route } from "../.ai/core/route.mjs";
import { evaluate, skills, run } from "../.ai/core/control.mjs";

const read = (file) =>
  readFileSync(new URL("../.ai/" + file, import.meta.url), "utf8").replaceAll(
    "\r\n",
    "\n",
  );
const project = JSON.parse(read("project.json"));

test("framework code matches the pinned upstream snapshot", () => {
  const { hashes } = JSON.parse(read("framework.lock.json"));
  assert.deepEqual(
    readdirSync(new URL("../.ai/core/", import.meta.url)).sort(),
    Object.keys(hashes).sort(),
  );
  for (const [file, expected] of Object.entries(hashes))
    assert.equal(
      createHash("sha256")
        .update(read("core/" + file))
        .digest("hex"),
      expected,
      file,
    );
});
test("all enterprise specialists and procedures load with legacy implementer", () => {
  const { roles } = validate(project);
  assert.equal(Object.keys(roles).length, 48);
  assert.equal(Object.keys(skills(project)).length, 26);
  assert.deepEqual(evaluate(project).failures, []);
  assert.deepEqual(
    run(project, "doctor", [], new URL("../", import.meta.url).pathname)
      .missingSources,
    [],
  );
});
test("review does not authorize implementation and privacy checks accumulate", () => {
  for (const host of ["codex", "claude", "github-copilot"]) {
    const result = recommend(project, host, "cli", "review consent handling", [
      "RefTestManagement.Ui/src/page.ts",
    ]);
    assert.equal(result.owner, "code-reviewer");
    assert.equal(result.access, "read-only");
    assert.equal(result.minimum, 4);
    assert.ok(result.reviewers.includes("privacy-reviewer"));
    assert.ok(result.reviewers.includes("accessibility-specialist"));
    assert.ok(result.assignments.every(a => a.score === null && a.verified === null));
    assert.equal(result.requiresHostCheck, true);
  }
});

import { resolveModel, resolveTask } from "../.ai/scripts/resolve-model.mjs";
import { fileURLToPath } from "node:url";
test("specialist defaults are preferences and not measured availability", () => {
  const root = fileURLToPath(new URL("../", import.meta.url));
  const result = resolveTask(
    root,
    "codex",
    "cli",
    ["ui", "privacy"],
    ["vision"],
  );
  assert.equal(result.owner, "angular-engineer");
  assert.equal(
    result.preference,
    resolveModel(root, "codex", "angular-engineer").model,
  );
  assert.equal(result.assignments[0].score, null);
  assert.equal(result.assignments[0].verified, null);
  const unsupported = resolveTask(root, "codex", "cli", ["ui"], ["unconfirmed"]);
  assert.equal(unsupported.model, null);
  assert.equal(unsupported.source, "manual");
  assert.equal(result.requiresHostCheck, true);
  assert.equal(
    resolveTask(root, "claude", "ide", ["backend"], [], { override: "chosen" })
      .model,
    "chosen",
  );
});

test("each assignment retains its own model duty and read-only review boundary", () => {
  const task = resolveTask(
    fileURLToPath(new URL("../", import.meta.url)),
    "claude",
    "ide",
    ["backend", "security"],
    [],
    { override: "user-choice" },
  );
  assert.equal(task.assignments[0].model, "user-choice");
  assert.equal(task.source, "explicit");
  assert.equal(task.assignments[0].source, "explicit");
  assert.equal(task.assignments[0].observed, null);
  assert.equal(task.assignments[0].reference, undefined);
  assert.equal(task.assignments[0].checked, undefined);
  assert.ok(
    task.assignments
      .slice(1)
      .every((a) => a.access === "read-only" && a.source !== "explicit" && a.score === null),
  );
  assert.ok(
    task.assignments.some(
      (a) => a.role === "security-reviewer" && a.task === "review",
    ),
  );
  assert.equal(
    run(project, "brief", ["referee-training-specialist"], ".").access,
    "read-only",
  );
  assert.equal(
    run(project, "brief", ["chief-coordinator"], ".").minimumTier,
    4,
  );
});

test("the pinned catalog scopes advice to the client without claiming measurements", () => {
  const snapshot = Date.parse("2026-12-28");
  for (const [host, surface, tags, capabilities, model, source] of [
    ["codex", "cloud", ["review"], [], "gpt-6.3-astra", "catalog"],
    ["codex", "cli", ["review"], [], "gpt-6.2-astra", "catalog"],
    ["codex", "cli", ["ui"], ["vision"], "gpt-6.1-terra", "catalog"],
    ["codex", "cli", ["ui", "privacy"], ["vision"], "gpt-6.2-astra", "catalog"],
    ["claude", "ide", ["docs"], [], "sonnet", "documentation"],
    ["claude", "cli", ["backend"], [], "opus", "documentation"],
    ["github-copilot", "ide", ["security"], [], "gemini-4-carbon", "documentation"],
    ["github-copilot", "github.com", ["security"], [], "gpt-6.3-astra", "documentation"],
    ["github-copilot", "ide", ["security"], ["vision"], null, "manual"],
  ]) {
    const result = route(project, host, surface, tags, capabilities, snapshot);
    assert.equal(result.model, model);
    assert.equal(result.source, source);
    assert.equal(result.assignments[0].score, null);
    assert.equal(result.assignments[0].verified, null);
  }
  const expired = route(project, "codex", "cli", ["review"], [], snapshot + 30 * 86400000);
  assert.equal(expired.model, null);
  assert.equal(expired.source, "manual");
});

import { packet } from "../.ai/core/packet.mjs";

test("manual progress reports use restricted tags and never confer approval", () => {
  const input = {
    PROVIDER: "github-copilot", SURFACE: "github.com", TASK: "review e2e privacy",
    WORK_ITEM: "42", PACKAGE: "2/5", STATUS: "blocked", GITHUB_SHA: "a".repeat(40),
  };
  const report = packet(project, input);
  assert.equal(report.owner, "code-reviewer");
  assert.equal(report.risk, "R4");
  assert.equal(report.progress.current, 2);
  assert.match(report.next, /Stop/);
  assert.match(report.authority, /None/);
  assert.ok(report.assignments.every(a => a.access === "read-only"));
  assert.throws(() => packet(project, { ...input, TASK: "review free text" }));
  assert.throws(() => packet(project, { ...input, STATUS: "approved" }));
  assert.throws(() => packet(project, { ...input, PACKAGE: "6/5" }));
});

test("GitHub handoff is manual, credential-free and only exports the validated packet", () => {
  const workflow = read("../.github/workflows/ai-handoff.yml");
  assert.match(workflow, /on:\n  workflow_dispatch:/);
  assert.match(workflow, /permissions:\n  contents: read/);
  assert.match(workflow, /persist-credentials: false/);
  assert.match(workflow, /node \.ai\/scripts\/sync\.mjs --check/);
  assert.match(workflow, /node \.ai\/core\/packet\.mjs \.ai\/project\.json/);
  assert.match(workflow, /path: \$\{\{ runner.temp \}\}\/handoff\.json/);
  assert.match(workflow, /retention-days: 7/);
  assert.doesNotMatch(workflow, /write|secrets\.|pull_request_target|run: \|[\s\S]*\$\{\{ inputs\./);
  assert.equal((workflow.match(/uses: actions\/[a-z-]+@[0-9a-f]{40} # v\d/g) ?? []).length, 3);
});

test("every host passes the RefTest routing gate including critical staff and path fixtures", () => {
  const report = evaluate(project);
  assert.equal(report.eligible, true);
  assert.ok(report.cases >= 39);
  for (const host of ["codex", "claude", "github-copilot"]) {
    const row = report.byHost[host];
    assert.equal(row.passed, report.cases);
    assert.ok(row.critical >= 30);
    assert.equal(row.criticalPassed, row.critical);
  }
  const drift = { ...project, keywords: { ...project.keywords, results: ["unused example"] } };
  const failed = evaluate(drift);
  assert.equal(failed.eligible, false);
  assert.ok(failed.byHost.codex.passed / failed.cases > 0.95);
  const stopped = run(drift, "handoff", ["codex", "cloud", "fix scoring"], ".");
  assert.equal(stopped.state, "investigate-only");
  assert.equal(stopped.access, "read-only");
  assert.equal(stopped.model, null);
  assert.match(stopped.next, /Stop/);
});

test("model exercise prompts remain separate from grading and live model evidence", () => {
  const exercise = run(project, "exercise", ["privacy"], ".");
  assert.match(exercise.prompt, /synthetic/);
  assert.match(exercise.regression, /complementary/);
  assert.throws(() => run(project, "scorecard", ["PRIVATE-missing"], "."),
    err => err.message.includes("private scorecard") && !err.message.includes("PRIVATE-missing"));
});

import { acceptance } from "../.ai/core/acceptance.mjs";

test("installed RefTest adapters and manual handoffs pass the same acceptance check used in CI", () => {
  const root = fileURLToPath(new URL("../", import.meta.url));
  const result = acceptance(project, root);
  assert.deepEqual(result.failures, []);
  assert.equal(result.skills, 26);
  assert.deepEqual(result.hosts, ["codex", "claude", "github-copilot"]);
  assert.match(result.liveVerification, /Manual checks required/);
  assert.match(read("../.github/workflows/pr.yml"), /run: node \.ai\/core\/acceptance\.mjs/);
});

import { verifyDiscovery } from "../.ai/core/discovery.mjs";
import { join } from "node:path";

test("native skill verification uses all RefTest procedures including the project-owned pair", () => {
  const root = fileURLToPath(new URL("../", import.meta.url));
  const records = Object.keys(skills(project)).map(name => ({
    name, enabled: true, source: "project", path: join(root, ".agents", "skills", name),
  }));
  const verify = () => verifyDiscovery(project, root, "github-copilot", records);
  assert.equal(verify().expected, 26);
  assert.equal(verify().passed, true);
  records.find(row => row.name === "deliver").enabled = false;
  records.find(row => row.name === "audit").source = "builtin";
  assert.deepEqual(verify().disabled, ["deliver"]);
  assert.deepEqual(verify().missing, ["audit"]);
  assert.equal(verify().passed, false);
});

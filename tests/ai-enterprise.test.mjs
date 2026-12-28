import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { createHash } from "node:crypto";
import { validate, recommend } from "../.ai/core/route.mjs";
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
    assert.equal(result.model, null);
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
  assert.equal(result.model, null);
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
  assert.ok(
    task.assignments
      .slice(1)
      .every((a) => a.access === "read-only" && a.model === null),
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

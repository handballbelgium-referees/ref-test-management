import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { createHash } from "node:crypto";
import { validate, recommend, route } from "../.ai/core/route.mjs";
import { evaluate, skills, run, progress } from "../.ai/core/control.mjs";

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
  for (const warning of ["retained before validation", "No private data", "Numeric ID only",
    "Separate dispatch authority", "Only the artifact"])
    assert.ok(workflow.includes(warning), warning);
  assert.doesNotMatch(workflow, /write|secrets\.|pull_request_target|run: \|[\s\S]*\$\{\{ inputs\./);
  assert.equal((workflow.match(/uses: actions\/[a-z-]+@[0-9a-f]{40} # v\d/g) ?? []).length, 3);
});

test("every host passes the RefTest routing gate including critical staff and path fixtures", () => {
  const report = evaluate(project);
  assert.equal(report.eligible, true);
  assert.ok(report.cases >= 41);
  for (const host of ["codex", "claude", "github-copilot"]) {
    const row = report.byHost[host];
    assert.equal(row.passed, report.cases);
    assert.ok(row.critical >= 32);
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

test("private evidence continuity includes recovery and redaction boundaries", () => {
  for (const file of ['.ai/templates/handoff.md', '.ai/knowledge/index.md']) {
    const guidance = readFileSync(new URL("../" + file, import.meta.url), "utf8");
    for (const name of ["index.json", "events.jsonl", "benchmark-evidence.json",
      "review-index.json", "verification-summary.json"])
      assert.ok(guidance.includes(name), name);
    assert.match(guidance, /first unverified package/);
    assert.match(guidance, /outside every checkout/);
  }
});

test("recovery guidance retains first failure and escalation evidence across handoffs", () => {
  const readDoc = file => readFileSync(new URL("../" + file, import.meta.url), "utf8");
  const guide = readDoc(".ai/knowledge/index.md");
  for (const [scenario, rule] of [
    ["H2/T3", "Record each rerun separately"], ["A2", "Preserve conflicting submissions"],
    ["W1", "paths, risk, dependencies or acceptance criteria"],
    ["K6", "Restoration needs separate authority"], ["Q6", "recovery history"],
    ["severity", "severity by demonstrated impact"]])
    assert.ok(guide.includes(rule), scenario);
  for (const file of ['.ai/templates/handoff.md', '.ai/templates/review.md'])
    for (const field of ["Original failure", "Each rerun", "Conflicting submissions",
      "separate Git permissions", "pending dependents"])
      assert.ok(readDoc(file).includes(field), field);
});

test("2.10.0 retains both critical planning consultations and reporting paths", () => {
  const lock = JSON.parse(read("framework.lock.json"));
  assert.equal(lock.version, "2.10.0");
  assert.match(lock.revision, /^[a-f0-9]{40}$/);
  assert.equal(Object.keys(lock.hashes).length, 14);
  for (const [text, specialist] of [
    ["Plan an AI framework change", "ai-platform-engineer"],
    ["Plan feature export anonymized RefTest statistics to CSV for authorized administrators", "reporting-engineer"],
  ]) {
    const result = recommend(project, "codex", "cloud", text);
    assert.equal(result.owner, "delivery-planner");
    assert.equal(result.access, "read-only");
    assert.ok(result.consulted.includes(specialist));
    assert.equal(result.separateReviewerRequired, true);
  }
  const reporting = recommend(project, "codex", "cloud", "Review changes",
    ["RefTestManagement.Infrastructure/Services/Reports/Synthetic.cs"]);
  for (const tag of ["report", "backend", "data"]) assert.ok(reporting.tags.includes(tag));
});

import { scorecard } from "../.ai/core/control.mjs";

test("offline comparison keeps private trial evidence out of selection and the profile", () => {
  const before = JSON.stringify(project);
  const trial = { scope: true, tools: true, correctness: true, regression: true };
  const card = { host: "codex", surface: "cloud", task: "review", tier: 4, id: "synthetic",
    verified: new Date().toISOString().slice(0, 10),
    trials: [{ ...trial, evidence: "private-alpha" },
      { ...trial, evidence: "private-beta", regression: false }] };
  const { candidate } = scorecard(project, card);
  assert.deepEqual(candidate.scores, [100, 50, 100, 100, 50]);
  assert.deepEqual(candidate.capabilities, []);
  assert.doesNotMatch(JSON.stringify(candidate), /private-|evidence|trials/);
  const result = route({ ...project, models: [candidate] }, "codex", "cloud", ["privacy"]);
  for (const assignment of result.assignments.filter(a => a.duty === "reviewer"))
    assert.equal(assignment.score, assignment.role === "code-reviewer" ? 82.5 : null);
  const unsafe = { ...card, trials: card.trials.map(t => ({ ...t, scope: false })) };
  assert.equal(scorecard(project, unsafe).candidate, null);
  assert.equal(JSON.stringify(project), before);
});

test("model withdrawal and expiry outrank measurements, text grades never imply vision", () => {
  const verified = "2026-12-28";
  const record = { host: "codex", surface: "cloud", task: "review", tier: 4,
    id: "gpt-6.3-astra", verified, capabilities: [], scores: [80, 100, 100, 100, 80] };
  const pick = (models, capabilities = [], age = 0) =>
    route({ ...project, selectionBenchmarks: [], models }, "codex", "cloud", ["review"], capabilities,
      Date.parse(verified) + age * 86400000).assignments[0];
  assert.equal(pick([record]).source, "benchmark");
  assert.equal(pick([record], ["vision"]).source, "catalog");
  assert.equal(pick([record], ["vision"]).score, null);
  assert.equal(pick([record, { ...record, available: false }], ["vision"]).model, null);
  assert.equal(pick([record], [], 30).source, "manual");
});

test("DV40 explicit owner choice supersedes Codex Cloud scoring without changing reviewers", () => {
  const root = fileURLToPath(new URL("../", import.meta.url));
  const baseline = resolveTask(root, "codex", "cloud", ["feature"]);
  const choice = resolveTask(root, "codex", "cloud", ["feature"], [], { override: "chosen" });
  assert.equal(choice.source, "explicit");
  assert.equal(choice.model, "chosen");
  assert.equal(choice.assignments[0].source, "explicit");
  assert.equal(choice.assignments[0].score, null);
  assert.equal(choice.assignments[0].verified, null);
  assert.deepEqual(choice.assignments.slice(1), baseline.assignments.slice(1));
  assert.equal(choice.requiresHostCheck, true);
});

test("Level 2 admission stays separate from existing benchmarks and excludes critical ranking", () => {
  const row = { task: "feature", tier: 3, host: "codex", surface: "cloud",
    id: "synthetic", verified: "2026-12-29", capabilities: [], available: true,
    scores: Array(5).fill(100), trials: 2, attribution: "host-accepted-selection",
    evidenceLevel: 2, runtimeVerified: false };
  const isolated = { ...project, models: [], selectionBenchmarks: [row,
    { ...row, task: "review", tier: 4 }, { ...row, task: "security", tier: 4 }] };
  const get = (tags, caps = [], age = 0) => route(isolated, "codex", "cloud", tags,
    caps, Date.parse(row.verified) + age * 86400000);
  const feature = get(["feature"]);
  assert.equal(feature.source, "selection-benchmark");
  assert.equal(feature.assignments[0].runtimeVerified, false);
  assert.equal(feature.assignments[0].score, 100);
  assert.equal(feature.assignments.find(a => a.role === "code-reviewer").score, 100);
  assert.equal(feature.assignments.find(a => a.role === "test-strategist").score, null);
  assert.equal(get(["feature"], ["vision"]).assignments[0].score, null);
  assert.equal(get(["feature"], [], 30).assignments[0].score, null);
  for (const tag of ["security", "privacy", "release", "identity", "incident"]) {
    const sensitive = get([tag]);
    assert.equal(sensitive.risk, "R4");
    assert.ok(sensitive.assignments.every(a => a.source !== "selection-benchmark"));
  }
  assert.throws(() => validate({ ...project, selectionBenchmarks: [{ ...row, runtimeVerified: true }] }));
  assert.throws(() => validate({ ...project, models: [row] }));
});

test("DV59 isolated failed admission restores only its change and preserves other edits", () => {
  const profile = structuredClone(project);
  const before = structuredClone(profile);
  const { selectionBenchmarks } = before;
  const proposed = [{ runtimeVerified: true }];
  profile.selectionBenchmarks = proposed;
  assert.throws(() => validate(profile));
  assert.equal(profile.selectionBenchmarks, proposed);
  if (selectionBenchmarks === undefined) delete profile.selectionBenchmarks;
  else profile.selectionBenchmarks = selectionBenchmarks;
  assert.deepEqual(profile, before);
  validate(profile);
});

test("DV48-49 successive UTC measurement days expire independently", () => {
  const legacy = { host: "codex", surface: "cloud", id: "synthetic", task: "review",
    tier: 4, verified: "2026-12-28", capabilities: [], scores: Array(5).fill(100) };
  const newer = { ...legacy, verified: "2026-12-29", evidenceLevel: 2, available: true,
    trials: 2, attribution: "host-accepted-selection", runtimeVerified: false };
  const isolated = { ...project, models: [legacy], selectionBenchmarks: [newer],
    catalog: [], usePublishedModels: false };
  const source = now => route(isolated, "codex", "cloud", ["review"], [], Date.parse(now)).source;
  assert.equal(source("2027-01-26T23:59:59.999Z"), "benchmark");
  assert.equal(source("2027-01-27T00:00:00Z"), "selection-benchmark");
  assert.equal(source("2027-01-27T23:59:59.999Z"), "selection-benchmark");
  assert.equal(source("2027-01-28T00:00:00Z"), "manual");
});

test("integrated 2.10.0 safeguards preserve assessment and evidence boundaries", () => {
  const lock = JSON.parse(read("framework.lock.json"));
  assert.ok(read("knowledge/compatibility.md").includes("local template commit " + lock.revision));
  const get = text => run(project, "route", ["codex", "cloud", text], ".");
  for (const text of ["Please, review permission changes", "I want a plan for an AI framework change",
    "Perform a read-only review of the feature", "Please perform an audit of the API"])
    assert.equal(get(text).access, "read-only");
  const csv = get("Plan export of anonymized RefTest statistics as a CSV for authorized administrators");
  assert.ok(csv.consulted.includes("reporting-engineer"));
  assert.ok(csv.reviewers.includes("privacy-reviewer"));
  assert.ok(get("Review AI workflows").tags.includes("ai"));
  assert.ok(get("Resume approved delivery").procedures.includes("deliver"));
  assert.ok(get("Refactor the API").procedures.includes("refactor"));
  for (const tag of ["security", "privacy"]) {
    const brief = run(project, "brief", [tag + "-reviewer"], ".");
    assert.ok(project.checks[tag].every(check => brief.possibleChecks.includes(check)));
  }
  const wp = { id: "A", access: "read-only", files: [], writePaths: [], after: [],
    owner: "audit-specialist", status: "pending" };
  const check = patch => progress(project, { version: 1, baseline: "base", packages: [{ ...wp, ...patch }] });
  assert.throws(() => check({}), /risk/);
  assert.throws(() => check({ risk: "R4" }), /review/);
  const pending = { risk: "R4", requiredReviews: ["code-reviewer"] };
  assert.equal(check(pending).next, "A");
  assert.throws(() => check({ ...pending, recoveryRequired: true }), /recovery/);
  const row = { host: "codex", surface: "cloud", id: "example", tier: 4, task: "feature",
    capabilities: [], verified: "2026-12-28", scores: Array(5).fill(100) };
  for (const patch of [{ privateNotes: "hidden" }, { evidenceLevel: "2" },
    { scores: [100, 100, 100, 0, 0] }, { task: ["feature"], available: false }])
    assert.throws(() => validate({ ...project, models: [{ ...row, ...patch }] }));
});

test("project routes preserve restrictions, critical roles and independent duties", () => {
  const match = text => run(project, "route", ["codex", "cloud", text], ".");
  for (const text of ["Inspect UI only", "No code edits. Check UI", "Review and change UI"])
    assert.equal(match(text).state, "investigate-only", text);
  assert.ok(match("Plan a CSV file export").tags.includes("report"));
  assert.ok(match("Review model selection").tags.includes("ai"));
  assert.equal(match("Change role-based access control").risk, "R4");
  const incident = route(project, "codex", "cloud", ["observability", "incident"]);
  const sameRole = incident.assignments.filter(a => a.role === incident.owner);
  assert.deepEqual(sameRole.map(a => a.duty), ["owner", "reviewer"]);
  assert.equal(sameRole[1].access, "read-only");
  assert.equal(sameRole[1].independentOfOwner, true);
  assert.equal(incident.separateReviewerRequired, true);
  assert.ok(incident.assignments.every(a => a.source !== "selection-benchmark"));
});

test("2.10.0 integration binds risk, declarations and critical classification", () => {
  const match = text => recommend(project, "codex", "cloud", text, ["RefTestManagement.Ui/src/page.ts"]);
  for (const text of ["Check UI then fix it", "You cannot edit UI files"])
    assert.equal(match(text).state, "investigate-only");
  for (const text of ["Promote a user to administrator", "Export personal-data to CSV"]) {
    const r = match(text);
    assert.equal(r.risk, "R4");
    assert.ok(r.reviewers.includes("security-reviewer"));
    assert.ok(r.assignments.every(a => a.source !== "selection-benchmark"));
  }
  const wp = { id: "A", access: "read-only", files: [], writePaths: [], after: [], risk: "R3",
    owner: "code-reviewer", routeTags: ["review"], requiredReviews: [], recoveryRequired: false,
    status: "pending" };
  const check = patch => progress(project, { version: 1, recordVersion: 2, baseline: "base",
    packages: [{ ...wp, ...patch }] });
  assert.equal(check({}).assurance, "current");
  for (const patch of [{risk:"R1"}, {routeTags:undefined}, {recoveryRequired:undefined}])
    assert.throws(() => check(patch));
});

test("DV78-84 explicit owner selection retains duties without displaced evidence", () => {
  const root = fileURLToPath(new URL("../", import.meta.url));
  for (const tags of [["feature"], ["feature","ui"], ["review"], ["security"]]) {
    const baseline = resolveTask(root, "codex", "cloud", tags);
    const original = route(project, "codex", "cloud", tags);
    assert.deepEqual(baseline.assignments, original.assignments);
    const { role, duty, task, tier, access } = original.assignments[0];
    for (const override of ["chosen", original.model, null]) {
      const explicit = resolveTask(root, "codex", "cloud", tags, [], { override });
      assert.equal(explicit.model, override);
      assert.equal(explicit.source, "explicit");
      assert.equal(explicit.requiresHostCheck, true);
      assert.deepEqual(explicit.assignments[0], { role, duty, task, tier, access,
        model: override, source: "explicit", observed: null, score: null, verified: null });
      assert.deepEqual(explicit.assignments.slice(1), original.assignments.slice(1));
    }
  }
});

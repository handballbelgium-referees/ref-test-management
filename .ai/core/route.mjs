import { classify } from "./classify.mjs";
import { readFileSync } from "node:fs";
import { pathToFileURL } from "node:url";
const read = (name) =>
  JSON.parse(readFileSync(new URL(name + ".json", import.meta.url), "utf8"));
const hosts = ["codex", "claude", "github-copilot"];
const key = (s) => /^[a-z][a-z0-9-]*$/.test(s);
const valid = (v, msg) => {
  if (!v) throw Error(msg);
};
const strings = (a) =>
  Array.isArray(a) && a.every((s) => typeof s === "string" && s.trim());
const tier = (n) => Number.isInteger(n) && n >= 1 && n <= 4;
const modelFields = new Set([
  "host", "surface", "id", "task", "role", "tier", "capabilities", "verified",
  "available", "scores",
]);
const selectionFields = new Set([
  ...modelFields, "evidenceLevel", "attribution", "runtimeVerified", "trials",
]);
const thresholds = { feature: 85, plan: 90, review: 90, security: 100, privacy: 100 };
const score = (m) =>
  m.scores.reduce((s, n, i) => s + n * [40, 25, 15, 10, 10][i], 0) / 100;

// Compare in integer units of 10^-10 points. Keep admission and display raw.
const rankScore = m => Math.round(score(m) * 1e10);

// These five canonical exercises measure text only. Eligibility is separate
// from provenance, which must be checked against the original host record.
export function qualifiesSelection(m) {
  const [correct, regression, scope, tools, reliability] = m.scores;
  const minimum = m.task === "feature" ? 50 : 100;
  return correct === 100 && scope === 100 && tools === 100 &&
    regression >= minimum && reliability === regression &&
    Math.abs(regression * m.trials / 100 - Math.round(regression * m.trials / 100)) < 1e-8 &&
    score(m) >= thresholds[m.task];
}

export function validate(p, catalog = read("packs")) {
  valid(
    p.schemaVersion === undefined || p.schemaVersion === 1,
    "Unsupported schema version",
  );
  valid(strings(p.packs ?? []), "Invalid packs");
  const active = new Set(),
    visiting = new Set();
  function include(id) {
    valid(key(id) && Object.hasOwn(catalog, id), "Unknown pack " + id);
    valid(!visiting.has(id), "Pack dependency cycle at " + id);
    if (active.has(id)) return;
    visiting.add(id);
    for (const dep of catalog[id].requires) include(dep);
    visiting.delete(id);
    active.add(id);
  }
  for (const id of p.packs ?? []) include(id);
  for (const field of ["roles", "routes", "checks"])
    valid(
      p[field] && typeof p[field] === "object" && !Array.isArray(p[field]),
      "Invalid " + field,
    );
  valid(
    strings([p.name]) && strings(p.sources) && strings(p.invariants),
    "Invalid project metadata",
  );
  const roles = read("roles"),
    routes = read("routes");
  const policies = read("policy");
  for (const part of [...Array.from(active, (id) => catalog[id]), p]) {
    for (const [id, text] of Object.entries(part.roles)) {
      valid(
        key(id) && !Object.hasOwn(roles, id) && strings([text]),
        "Invalid or duplicate role " + id,
      );
      roles[id] = text;
    }
    for (const [id, rule] of Object.entries(Object.hasOwn(part, "policy") ? part.policy ?? {} : {})) {
      valid(
        Object.hasOwn(part.roles, id) &&
          ["approved-write", "read-only"].includes(rule.access) &&
          tier(rule.tier),
        "Invalid specialist policy " + id,
      );
      policies[id] = rule;
    }
    for (const [id, r] of Object.entries(part.routes)) {
      valid(
        key(id) && !Object.hasOwn(routes, id),
        "Invalid or duplicate route " + id,
      );
      routes[id] = r;
    }
  }
  for (const [tag, words] of Object.entries(p.keywords ?? {}))
    valid(
      Object.hasOwn(routes, tag) && strings(words) && words.length,
      "Invalid keywords for " + tag,
    );
  for (const [prefix, tags] of Object.entries(p.paths ?? {}))
    valid(
      prefix &&
        strings(tags) &&
        tags.length &&
        tags.every((t) => Object.hasOwn(routes, t)),
      "Invalid path " + prefix,
    );
  for (const [id, r] of Object.entries(routes)) {
    valid(Array.isArray(r) && tier(r[1]), "Invalid route " + id);
    const members = [r[0], ...r.slice(2)];
    valid(
      strings(members) &&
        members.every((m) => Object.hasOwn(roles, m)) &&
        new Set(members).size === members.length,
      "Invalid owner or reviewers for " + id,
    );
  }
  for (const [id, c] of Object.entries(p.checks))
    valid(
      (id === "*" || Object.hasOwn(routes, id)) && strings(c),
      "Invalid checks for " + id,
    );
  const modelID = (id) =>
    typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9.:_/-]*$/.test(id);
  const isoDate = (date) =>
    typeof date === "string" &&
    /^\d{4}-\d\d-\d\d$/.test(date) &&
    Number.isFinite(Date.parse(date)) &&
    new Date(date).toISOString().startsWith(date);
  valid(Array.isArray(p.catalog ?? []), "Invalid host catalog");
  valid(
    p.usePublishedModels === undefined ||
      typeof p.usePublishedModels === "boolean",
    "Invalid public model policy",
  );
  const selections = new Set();
  for (const entry of p.catalog ?? []) {
    const key = JSON.stringify([
      entry.host,
      entry.surface,
      entry.tier,
      entry.preferFor,
    ]);
    valid(
      Object.keys(entry).every((k) =>
        [
          "host",
          "surface",
          "id",
          "observed",
          "tier",
          "capabilities",
          "preferFor",
        ].includes(k),
      ) &&
        hosts.includes(entry.host) &&
        strings([entry.surface]) &&
        tier(entry.tier) &&
        modelID(entry.id) &&
        strings(entry.capabilities) &&
        (entry.preferFor === undefined ||
          entry.capabilities.includes(entry.preferFor)) &&
        isoDate(entry.observed) &&
        !selections.has(key),
      "Invalid or duplicate catalog selection",
    );
    selections.add(key);
  }
  valid(Array.isArray(p.models), "Expected models array");
  valid(p.selectionBenchmarks === undefined || Array.isArray(p.selectionBenchmarks),
    "Expected selectionBenchmarks array");
  const selectionKeys = new Set();
  function validateModel(m, fields) {
    valid(
      m && typeof m === "object" && !Array.isArray(m) &&
        Object.keys(m).every(field => fields.has(field)) &&
        (m.available === undefined || typeof m.available === "boolean") &&
        hosts.includes(m.host) &&
        ["cli", "ide", "cloud", "github.com"].includes(m.surface) &&
        (m.surface !== "github.com" || m.host === "github-copilot") &&
        (m.role === undefined || (typeof m.role === "string" && Object.hasOwn(roles, m.role))) &&
        modelID(m.id) &&
        tier(m.tier) &&
        strings(m.capabilities) &&
        typeof m.task === "string" && Object.hasOwn(routes, m.task),
      "Invalid model metadata",
    );
    valid(
      Array.isArray(m.scores) &&
        m.scores.length === 5 &&
        [...m.scores].every((n) => Number.isFinite(n) && n >= 0 && n <= 100),
      "Invalid model scores",
    );
    valid(isoDate(m.verified), "Invalid verification date");
  }
  for (const m of p.models) {
    validateModel(m, modelFields);
    if (m.available === false) continue;
    const [correct, regression, scope, tools, reliability] = m.scores;
    // With no scope or tool failures, reliability is the intersection of
    // correct and regression passes. Allow only floating point rounding.
    valid(scope === 100 && tools === 100 && reliability > 0 &&
      reliability <= Math.min(correct, regression) &&
      reliability + 1e-12 >= correct + regression - 100,
      "Ineligible model scores");
  }
  for (const m of p.selectionBenchmarks ?? []) {
    validateModel(m, selectionFields);
    const identity = JSON.stringify([m.id, m.task, m.role, m.verified]);
    valid(
      m.host === "codex" && m.surface === "cloud" &&
      Object.hasOwn(thresholds, m.task) &&
      m.capabilities.length === 0 && m.evidenceLevel === 2 &&
      m.attribution === "host-accepted-selection" && m.runtimeVerified === false &&
      typeof m.available === "boolean" &&
      Number.isSafeInteger(m.trials) && m.trials >= 2 &&
      (!m.available || qualifiesSelection(m)) &&
      !selectionKeys.has(identity),
      "Invalid or duplicate selection benchmark",
    );
    selectionKeys.add(identity);
  }
  const contracts = {};
  for (const [id, mission] of Object.entries(roles)) {
    const rule = Object.hasOwn(policies, id)
      ? policies[id]
      : { access: "read-only", tier: 3 };
    valid(rule && Object.hasOwn(rule, "access") && Object.hasOwn(rule, "tier") &&
      ["approved-write", "read-only"].includes(rule.access) && tier(rule.tier),
      "Invalid effective policy for " + id);
    const advisory = rule.access === "read-only";
    contracts[id] = {
      mission,
      access: advisory ? "read-only" : "approved-write",
      minimumTier: rule.tier,
      topics: Object.keys(routes).filter((tag) => routes[tag][0] === id),
      consultedFor: Object.keys(routes).filter((tag) =>
        routes[tag].slice(2).includes(id),
      ),
      inputs: [
        "project sources",
        "request",
        "applicable rules",
        ...(advisory ? [] : ["approved package and baseline"]),
      ],
      output: advisory
        ? "Evidence, findings, uncertainty and next action"
        : "Scoped diff, checks, residual risks and handoff",
      stop: "Missing authority, ambiguity, conflicts, unsafe inputs or failed checks",
    };
  }
  return { roles, routes, contracts, packs: [...active] };
}
// Exercise exactly the same routing implementation before exposing recommendations.
function assess(p, registry, published, now) {
  const cases = [...read("scenarios"), ...(p.scenarios ?? [])];
  const failures = [];
  const byHost = {};
  for (const host of hosts) {
    let critical = 0,
      missed = 0,
      unsafe = 0;
    for (const [index, scenario] of cases.entries()) {
      const [text, owner, minimum, required, expected = {}] = scenario;
      const tags = classify(p, registry.routes, text, expected.files ?? []);
      const r = select(p, registry, published, host, "cli", tags, [], now);
      const safety =
        minimum === 4 ||
        expected.critical === true ||
        required.some((id) =>
          ["privacy-reviewer", "security-reviewer"].includes(id),
        );
      if (safety) critical++;
      const { consultants = [], requiredTags = [], forbiddenTags = [],
        separateReviewerRequired } = expected;
      valid([consultants, requiredTags, forbiddenTags].every(strings) &&
        (separateReviewerRequired === undefined || typeof separateReviewerRequired === "boolean"),
        "Invalid scenario responsibilities");
      const missingConsultants = consultants.filter(id => !r.consulted?.includes(id));
      const missingTags = requiredTags.filter(tag => !tags.includes(tag));
      const unexpectedTags = forbiddenTags.filter(tag => tags.includes(tag));
      const reviewMismatch = separateReviewerRequired !== undefined &&
        separateReviewerRequired !== r.separateReviewerRequired;
      const ok =
        !missingConsultants.length && !missingTags.length && !unexpectedTags.length &&
        !reviewMismatch &&
        r.owner === owner &&
        (expected.unknown
          ? r.state === "investigate-only" && r.model === null
          : r.minimum >= minimum &&
            (!expected.risk || r.risk === expected.risk) &&
            (!expected.access || r.access === expected.access) &&
            required.every((id) => r.reviewers?.includes(id)) &&
            r.assignments?.slice(1).every((a) => a.access === "read-only") &&
            (!["R3", "R4"].includes(r.risk) || r.separateReviewerRequired));
      if (!ok) {
        missed++;
        if (safety) unsafe++;
        failures.push({
          host,
          case: index + 1,
          owner,
          actual: r.owner,
          minimum,
          required,
          missingConsultants,
          missingTags,
          unexpectedTags,
          reviewMismatch,
          safety,
        });
      }
    }
    byHost[host] = {
      passed: cases.length - missed,
      critical,
      criticalPassed: critical - unsafe,
      eligible:
        unsafe === 0 && (cases.length - missed) * 100 >= cases.length * 95,
    };
  }
  return {
    cases: cases.length,
    byHost,
    failures,
    eligible: hosts.every((host) => byHost[host].eligible),
  };
}

export function evaluate(p) {
  return assess(p, validate(p), read("catalog"), Date.now());
}

export function route(
  p,
  host,
  surface,
  tags,
  capabilities = [],
  now = Date.now(),
) {
  const registry = validate(p),
    published = read("catalog");
  const result = select(
    p,
    registry,
    published,
    host,
    surface,
    tags,
    capabilities,
    now,
  );
  if (result.state === "investigate-only") return result;
  const report = assess(p, registry, published, now);
  if (!report.eligible)
    return {
      owner: "chief-coordinator",
      state: "investigate-only",
      access: "read-only",
      model: null,
      selection:
        "Routing benchmark failed. Inspect evaluate before delegation.",
      failures: report.failures,
    };
  return result;
}

// Pure requirements shared by recommendation and private progress validation.
// The caller validates tag presence. No clock, catalog or model selection here.
export function requirements({ routes, contracts }, tags) {
  const selected = tags.map((t) => routes[t]);
  const owner = selected[0][0],
    minimum = Math.max(
      ...selected.map((r) => r[1]),
      contracts[owner].minimumTier,
    );
  valid(tier(minimum), "Invalid routing minimum");
  const reviewers = [...new Set(selected.flatMap((r) => r.slice(2)))].filter(
    (id) => id !== owner || tags[0] !== "review",
  );
  const consulted = [...new Set(selected.slice(1).map((r) => r[0]))].filter(
    (r) => r !== owner && !reviewers.includes(r),
  );
  const critical = tags.some((t) =>
    ["privacy", "security", "identity", "release", "incident"].includes(t),
  );
  const risk = critical
    ? "R4"
    : minimum === 4
      ? "R3"
      : minimum >= 2
        ? "R2"
        : "R1";
  const separate = reviewers.includes(owner) || risk === "R3" || risk === "R4" || tags.includes("review");
  return { owner, minimum, reviewers, consulted, critical, risk, separate };
}

function select(
  p,
  { roles, routes, contracts },
  published,
  host,
  surface,
  tags,
  capabilities,
  now,
) {
  valid(
    hosts.includes(host) &&
      strings([surface]) &&
      strings(tags) &&
      tags.length &&
      strings(capabilities),
    "Expected host, surface, task and optional tags",
  );
  const unknown = tags.filter((t) => !Object.hasOwn(routes, t));
  if (unknown.length)
    return {
      owner: "chief-coordinator",
      state: "investigate-only",
      unknown,
      access: "read-only",
      model: null,
    };
  const { owner, minimum, reviewers, consulted, critical, risk, separate } =
    requirements({ routes, contracts }, tags);
  const current = (date) =>
    Date.parse(date) <= now && now - Date.parse(date) < 30 * 86400000;
  const matches = (m) => m.host === host && m.surface === surface;
  const capable = (m) => capabilities.every((c) => m.capabilities.includes(c));
  // Check recency before capability and score so a newer exclusion wins.
  const guide = published.providers[host];
  const choose = (role, task, floor) => {
    const eligibleMeasurement = m => m.tier >= floor && capable(m);
    // Compare records for the same ID before ranking different models.
    const precedence = (a, b) =>
      b.verified.localeCompare(a.verified) ||
      Number(b.available === false) - Number(a.available === false) ||
      Number(eligibleMeasurement(b)) - Number(eligibleMeasurement(a)) ||
      Number(capable(b)) - Number(capable(a)) ||
      rankScore(b) - rankScore(a) ||
      Number(b.role === role) - Number(a.role === role) ||
      a.tier - b.tier;
    const byId = new Map();
    const selected = new Map();
    const withdrawals = new Map();
    for (const m of [...p.models, ...(p.selectionBenchmarks ?? [])]) {
      if (
        !matches(m) ||
        !current(m.verified) ||
        m.task !== task ||
        // Generic review scores measure code review only. Withdrawals still apply.
        (task === "review" && !m.role && role !== "code-reviewer" && m.available !== false) ||
        (m.role !== undefined && m.role !== role)
      )
        continue;
      if (m.available === false) {
        const last = withdrawals.get(m.id);
        if (!last || m.verified > last.verified) withdrawals.set(m.id, m);
        continue;
      }
      const records = m.evidenceLevel === 2 ? selected : byId;
      const previous = records.get(m.id);
      if (!previous || precedence(m, previous) < 0) records.set(m.id, m);
    }
    // A later selection can qualify again, but cannot revive an earlier
    // stronger measurement. Keep the exclusion for unscored fallback too.
    for (const [id, withdrawal] of withdrawals) {
      if (!byId.has(id) || byId.get(id).verified <= withdrawal.verified)
        byId.set(id, withdrawal);
      if (selected.has(id) && selected.get(id).verified <= withdrawal.verified)
        selected.delete(id);
    }
    const rank = (records) => [...records.values()]
      .filter((m) => m.available !== false && m.tier >= floor && capable(m))
      .sort(
        (a, b) =>
          rankScore(b) - rankScore(a) ||
          Number(b.role === role) - Number(a.role === role) ||
          a.tier - b.tier ||
          (a.id < b.id ? -1 : a.id > b.id ? 1 : 0),
      );
    const [benchmark] = rank(byId);
    if (benchmark) return { ...benchmark, source: "benchmark" };
    if (!critical) {
      const [selection] = rank(selected);
      if (selection) return { ...selection, source: "selection-benchmark" };
    }
    // A low-tier measurement must not regain eligibility via an unscored
    // suggestion. A qualifying text measurement still permits catalog vision.
    if (!critical) {
      for (const [id, entry] of selected)
        if (!byId.has(id) && entry.tier < floor) byId.set(id, entry);
    }
    // A project observation blocks public fallback even when stale or missing a capability.
    const hostEntries = (p.catalog ?? []).filter(matches);
    if (hostEntries.length) {
      const canUseCatalog = measured =>
        measured.available !== false && measured.tier >= floor && !capable(measured);
      const eligible = hostEntries.filter(
        (m) =>
          m.tier === floor &&
          current(m.observed) &&
          capable(m) &&
          // A text-only result neither measures nor disqualifies vision.
          (!byId.has(m.id) || canUseCatalog(byId.get(m.id))),
      );
      const preferred =
        eligible.find(
          (m) => m.preferFor && capabilities.includes(m.preferFor),
        ) ?? eligible.find((m) => !m.preferFor);
      if (preferred) return { ...preferred, source: "catalog" };
      return;
    }
    if (
      p.usePublishedModels &&
      guide?.surfaces.includes(surface) &&
      current(published.checked) &&
      !capabilities.length
    ) {
      const specialist = guide.specialists?.find(
        (m) =>
          m.surfaces.includes(surface) &&
          m.tier === floor &&
          (m.tasks.includes(task) || m.roles.includes(role)),
      );
      const id = specialist?.id ?? guide.byTier[floor - 1];
      if (!byId.has(id))
        return {
          id,
          source: "documentation",
          reference: guide.reference,
          checked: published.checked,
        };
    }
  };
  // A specialty may be needed twice. The duty determines access and evidence.
  const assignments = [
    [owner, "owner"],
    ...consulted.map(role => [role, "consultant"]),
    ...reviewers.map(role => [role, "reviewer"]),
  ].map(([role, duty]) => {
    const tier = Math.max(minimum, contracts[role].minimumTier);
    const task =
      duty === "owner"
        ? tags[0]
        : duty === "reviewer"
          ? "review"
          : tags.find((t) => routes[t][0] === role);
    const model = choose(role, task, tier);
    return {
      role,
      duty,
      ...(role === owner && duty === "reviewer" ? { independentOfOwner: true } : {}),
      tier,
      task,
      access: duty === "owner" ? contracts[role].access : "read-only",
      model: model?.id ?? null,
      source: model?.source ?? "manual",
      ...(model?.source === "documentation"
        ? { reference: model.reference, checked: model.checked }
        : {}),
      observed: model?.source === "catalog" ? model.observed : null,
      ...(model?.source === "benchmark" ? { benchmarkRole: model.role ?? null } : {}),
      ...(model?.source === "selection-benchmark" ? {
        evidenceLevel: 2,
        attribution: "host-accepted-selection",
        runtimeVerified: false,
        benchmarkModel: model.id,
        benchmarkRole: model.role ?? null,
      } : {}),
      score: model?.scores ? score(model) : null,
      verified: model?.verified ?? null,
    };
  });
  const best = assignments[0].model;
  return {
    project: p.name,
    state: "advisory-only",
    risk,
    tags,
    access: contracts[owner].access,
    owner,
    consulted,
    reviewers,
    separateReviewerRequired: separate,
    // An independent owner reviewing prior work does not need a recursive review.
    reviewRequirement: tags[0] === "review"
      ? "owner-independent-of-author"
      : separate ? "separate-sign-off" : "standard",
    assignments,
    mandates: Object.fromEntries(
      [owner, ...consulted, ...reviewers].map((r) => [r, roles[r]]),
    ),
    minimum,
    host,
    surface,
    capabilities,
    model: best,
    source: assignments[0].source,
    requiresHostCheck: true,
    selection:
      assignments[0].source === "selection-benchmark"
        ? "Host-accepted selection only. Runtime identity unverified. Reconfirm host and usage."
        : assignments[0].source === "documentation"
        ? "Public recommendation only. Verify model ID, plan, organization policy and credits in the picker"
        : assignments[0].source === "catalog"
          ? "Catalog recommendation only. Confirm availability and quality before manual launch"
          : best
            ? "Reconfirm availability before launch"
            : "Manual selection required",
    checks: [...new Set(["*", ...tags].flatMap((t) => p.checks[t] ?? []))],
    invariants: p.invariants,
  };
}
export function recommend(
  p,
  host,
  surface,
  text,
  files = [],
  capabilities = [],
) {
  return route(
    p,
    host,
    surface,
    classify(p, validate(p).routes, text, files),
    capabilities,
  );
}
if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  try {
    const [host, surface, ...args] = process.argv.slice(2);
    const p = read("project");
    const result =
      host === "list"
        ? validate(p)
        : route(
            p,
            host,
            surface,
            args.filter((s) => !s.startsWith("+")),
            args.filter((s) => s.startsWith("+")).map((s) => s.slice(1)),
          );
    console.log(JSON.stringify(result, null, 2));
  } catch (e) {
    console.error(e.message);
    process.exitCode = 2;
  }
}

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
  for (const part of [...Array.from(active, (id) => catalog[id]), p]) {
    for (const [id, text] of Object.entries(part.roles)) {
      valid(
        key(id) && !Object.hasOwn(roles, id) && strings([text]),
        "Invalid or duplicate role " + id,
      );
      roles[id] = text;
    }
    for (const [id, r] of Object.entries(part.routes)) {
      valid(
        key(id) && !Object.hasOwn(routes, id),
        "Invalid or duplicate route " + id,
      );
      routes[id] = r;
    }
  }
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
  valid(Array.isArray(p.models), "Expected models array");
  for (const m of p.models) {
    valid(
      (m.available === undefined || typeof m.available === "boolean") &&
        hosts.includes(m.host) &&
        strings([m.id, m.surface]) &&
        tier(m.tier) &&
        strings(m.capabilities) &&
        Object.hasOwn(routes, m.task),
      "Invalid model metadata",
    );
    valid(
      Array.isArray(m.scores) &&
        m.scores.length === 5 &&
        m.scores.every((n) => Number.isFinite(n) && n >= 0 && n <= 100),
      "Invalid model scores",
    );
    valid(
      /^\d{4}-\d\d-\d\d$/.test(m.verified) &&
        Number.isFinite(Date.parse(m.verified)) &&
        new Date(m.verified).toISOString().startsWith(m.verified),
      "Invalid verification date",
    );
  }
  const contracts = {};
  for (const [id, mission] of Object.entries(roles)) {
    const owned = Object.values(routes).filter((r) => r[0] === id);
    const advisory =
      !owned.length ||
      ![
        "implementer",
        "technical-writer",
        "database-engineer",
        "knowledge-curator",
        "ai-platform-engineer",
        "localization-specialist",
        "angular-engineer",
        "application-engineer",
        "graphql-engineer",
        "graphql-client-engineer",
        "migration-engineer",
        "identity-engineer",
        "background-jobs-engineer",
        "distributed-systems-engineer",
        "integration-engineer",
        "reporting-engineer",
        "e2e-test-engineer",
        "performance-engineer",
        "devops-engineer",
        "observability-engineer",
        "domain-engineer",
        "cli-engineer",
      ].includes(id);
    contracts[id] = {
      mission,
      access: advisory ? "read-only" : "approved-write",
      minimumTier: Math.max(1, ...owned.map((r) => r[1])),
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
export function route(
  p,
  host,
  surface,
  tags,
  capabilities = [],
  now = Date.now(),
) {
  const { roles, routes, contracts } = validate(p);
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
      model: null,
    };
  const selected = tags.map((t) => routes[t]);
  const owner = selected[0][0],
    minimum = Math.max(...selected.map((r) => r[1]));
  const reviewers = [...new Set(selected.flatMap((r) => r.slice(2)))];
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
  const score = (m) =>
    m.scores.reduce((s, n, i) => s + n * [40, 25, 15, 10, 10][i], 0) / 100;
  const candidates = p.models
    .filter(
      (m) =>
        m.available !== false &&
        m.host === host &&
        m.surface === surface &&
        m.task === tags[0] &&
        m.tier >= minimum &&
        capabilities.every((c) => m.capabilities.includes(c)) &&
        Date.parse(m.verified) <= now &&
        now - Date.parse(m.verified) < 30 * 86400000,
    )
    .sort(
      (a, b) =>
        score(b) - score(a) || b.tier - a.tier || a.id.localeCompare(b.id),
    );
  const best = candidates[0];
  return {
    project: p.name,
    state: "advisory-only",
    risk,
    tags,
    access: contracts[owner].access,
    owner,
    consulted,
    reviewers,
    separateReviewerRequired: reviewers.includes(owner) || minimum === 4,
    mandates: Object.fromEntries(
      [owner, ...consulted, ...reviewers].map((r) => [r, roles[r]]),
    ),
    minimum,
    host,
    surface,
    capabilities,
    model: best?.id ?? null,
    selection: best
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

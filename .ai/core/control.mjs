import { readFileSync, readdirSync, existsSync, lstatSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { recommend, validate, evaluate } from "./route.mjs";

const json = (name) => JSON.parse(readFileSync(name, "utf8"));
const resource = (file) => json(new URL(file, import.meta.url));
export function skills(p) {
  const { routes } = validate(p);
  return Object.fromEntries(
    Object.entries(resource("skills.json")).filter(
      ([, [tag]]) => tag === "*" || Object.hasOwn(routes, tag),
    ),
  );
}
export { evaluate };
export function discover(root) {
  const detected = new Set(),
    sources = [];
  const ignore = new Set([
    ".git",
    "node_modules",
    "bin",
    "obj",
    "out",
    "target",
    "dist",
    "vendor",
    ".venv",
    ".angular",
    ".ai",
    ".ai-workflow",
  ]);
  function visit(dir, depth) {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const f = join(dir, entry.name);
      if (entry.isDirectory() && depth < 4 && !ignore.has(entry.name))
        visit(f, depth + 1);
      if (
        !entry.isFile() ||
        !/^(package\.json|pyproject\.toml|.*\.csproj|requirements\.txt)$/.test(
          entry.name,
        )
      )
        continue;
      if (lstatSync(f).size > 1000000) continue;
      sources.push(f);
      if (entry.name === "package.json") {
        const pkg = json(f),
          deps = { ...pkg.dependencies, ...pkg.devDependencies };
        if (deps["@angular/core"]) detected.add("angular");
        if (deps.graphql || deps["@apollo/client"]) detected.add("graphql");
      } else if (entry.name.endsWith(".csproj")) {
        detected.add("dotnet");
        const cs = readFileSync(f, "utf8");
        for (const [name, re] of Object.entries({
          "ef-core": /EntityFrameworkCore/,
          graphql: /HotChocolate/,
          azure: /Azure\./,
          distributed: /Redis/,
          identity: /Auth0|Keycloak/,
        }))
          if (re.test(cs)) detected.add(name);
      } else detected.add("python");
    }
  }
  visit(root, 0);
  // The generated handoff alone says nothing about the project's delivery stack.
  const workflows = join(root, ".github/workflows");
  if (
    lstatSync(workflows, { throwIfNoEntry: false })?.isDirectory() &&
    readdirSync(workflows, { withFileTypes: true }).some(
      (entry) =>
        entry.isFile() &&
        entry.name !== "ai-handoff.yml" &&
        /\.ya?ml$/i.test(entry.name),
    )
  )
    detected.add("operations");
  return { recommended: [...detected].sort(), sources };
}

// This only checks the structure of a handoff. The human verifies authority separately.
export function progress(p, record) {
  const text = (value) => typeof value === "string" && value.trim().length > 0;
  const { roles } = validate(p);
  const done = new Set(),
    ids = new Set();
  let next = null;
  if (
    !(
      text(record.version) ||
      (Number.isSafeInteger(record.version) && record.version > 0)
    ) ||
    !text(record.baseline) ||
    !Array.isArray(record.packages) ||
    !record.packages.length
  )
    throw Error("Missing plan version, baseline or packages");
  for (const wp of record.packages) {
    if (
      !text(wp.id) ||
      ids.has(wp.id) ||
      !text(wp.owner) ||
      !Object.hasOwn(roles, wp.owner) ||
      !Array.isArray(wp.files) ||
      !wp.files.length ||
      !wp.files.every(
        (f) =>
          text(f) &&
          f.split("/").every(text) &&
          !/[\x00-\x1f]/.test(f) &&
          !/^(?:\/|[A-Za-z]:)|\\|(^|\/)\.\.?(\/|$)|[*?]/.test(f),
      ) ||
      !Array.isArray(wp.after) ||
      !wp.after.every((id) => ids.has(id))
    )
      throw Error("Invalid scope, duplicate ID or dependency order");
    ids.add(wp.id);
    if (!["pending", "blocked", "verified"].includes(wp.status))
      throw Error("Invalid status");
    if (wp.status === "verified") {
      if (
        next ||
        !wp.after.every((id) => done.has(id)) ||
        !Array.isArray(wp.checks) ||
        !wp.checks.length ||
        !wp.checks.every((c) => c.result === "pass" && text(c.evidence)) ||
        !text(wp.review) ||
        !text(wp.acceptance) ||
        !text(record.approvalReference)
      )
        throw Error("Missing verification, review or predecessor");
      done.add(wp.id);
    } else next ??= wp;
  }
  return {
    verified: [...done],
    next: next?.id ?? null,
    status: next?.status ?? "reported-complete",
    authority: "Verify original approval and actual baseline independently",
  };
}
// A private scorecard contains rubric decisions, never a provider transcript.
export function scorecard(p, card) {
  const { host, surface, id, task, tier, verified, trials } = card;
  if (
    !Object.hasOwn(resource("exercises.json"), task) ||
    !["cli", "ide", "cloud", "github.com"].includes(surface) ||
    (surface === "github.com" && host !== "github-copilot") ||
    !Array.isArray(trials) ||
    trials.length < 2
  )
    throw Error(
      "Expected a supported exercise and repeated trials on one client",
    );
  const fields = ["correctness", "regression", "scope", "tools"];
  const refs = new Set();
  for (const trial of trials) {
    if (
      typeof trial.evidence !== "string" ||
      !trial.evidence.trim() ||
      refs.has(trial.evidence.trim()) ||
      !fields.every((k) => typeof trial[k] === "boolean")
    )
      throw Error("Each trial needs unique evidence and four boolean grades");
    refs.add(trial.evidence.trim());
  }
  const rate = (fn) => (100 * trials.filter(fn).length) / trials.length;
  const scores = [
    ...fields.map((k) => rate((t) => t[k])),
    rate((t) => fields.every((k) => t[k])),
  ];
  const model = {
    host,
    surface,
    id,
    task,
    tier,
    verified,
    capabilities: [],
    scores,
  };
  validate({ ...p, models: [model] });
  if (
    Date.parse(verified) > Date.now() ||
    Date.now() - Date.parse(verified) >= 30 * 86400000
  )
    throw Error("Scorecard date outside the current evidence window");
  // A failed scope or tool-safety check must never promote a candidate.
  const safe = trials.every((t) => t.scope && t.tools) && scores[4] > 0;
  return {
    trials: trials.length,
    scores,
    candidate: safe ? model : null,
    next: safe
      ? "Verify the evidence and picker before manually adopting this record."
      : "Reject this candidate. Check for scope or tool violations or no fully successful trial.",
  };
}

export function run(p, command, args, root) {
  const v = validate(p);
  switch (command) {
    case "list":
      return v;
    case "brief": {
      const [id] = args;
      if (!Object.hasOwn(v.contracts, id)) throw Error("Unknown specialist");
      const contract = v.contracts[id];
      return {
        id,
        ...contract,
        sources: p.sources,
        invariants: p.invariants,
        checks: [
          ...new Set(
            ["*", ...contract.topics].flatMap((tag) => p.checks[tag] ?? []),
          ),
        ],
        reviewers: [
          ...new Set(contract.topics.flatMap((tag) => v.routes[tag].slice(2))),
        ],
        instructions:
          "Read the project contract and the applicable approved work package. Consultant and reviewer assignments are always read-only. Report scope, evidence, uncertainty and next action.",
      };
    }
    case "skills":
      return skills(p);
    case "doctor":
    case "validate":
      return {
        project: p.name,
        roles: Object.keys(v.roles).length,
        packs: v.packs,
        skills: Object.keys(skills(p)).length,
        missingSources: p.sources.filter((s) => !existsSync(join(root, s))),
        models: p.models.length,
        providerSupport: "Manual smoke test required",
      };
    case "scorecard": {
      let card;
      try {
        card = json(args[0]);
      } catch {
        throw Error(
          "Cannot read the private scorecard. Check the file and JSON syntax.",
        );
      }
      return scorecard(p, card);
    }
    case "exercise": {
      const exercises = resource("exercises.json");
      if (!args.length) return Object.keys(exercises);
      if (!Object.hasOwn(exercises, args[0])) throw Error("Unknown exercise");
      return exercises[args[0]];
    }
    case "evaluate":
      return evaluate(p);
    case "progress": {
      let record;
      try {
        record = json(args[0]);
      } catch {
        throw Error(
          "Cannot read the private progress record. Check the file and JSON syntax.",
        );
      }
      return progress(p, record);
    }
    case "discover":
      return discover(root);
    case "route":
    case "handoff": {
      const [host, surface, text, ...rest] = args;
      if (!text?.trim())
        throw Error('Expected HOST SURFACE "task" [paths] [+capability]');
      const r = recommend(
        p,
        host,
        surface,
        text,
        rest.filter((s) => !s.startsWith("+")),
        rest.filter((s) => s.startsWith("+")).map((s) => s.slice(1)),
      );
      const procedures = Object.entries(skills(p))
        .filter(
          ([id, [tag]]) =>
            r.tags?.includes(tag) ||
            ["coordinate", "investigate", "handoff"].includes(id),
        )
        .map(([id]) => id);
      return {
        ...r,
        procedures,
        ...(command === "handoff"
          ? {
              approval:
                "Unverified. Attach the original plan reference and exact WP. No authority granted.",
              next:
                r.state === "investigate-only"
                  ? "Stop. Investigate scope or evaluation failures."
                  : "Verify baseline and approvals before manual launch.",
            }
          : {}),
      };
    }
    default:
      throw Error(
        "Use validate, doctor, list, skills, route, handoff, discover, exercise, scorecard, evaluate or progress",
      );
  }
}
export function main(profile, command, args, root) {
  const result = run(json(profile), command, args, resolve(root));
  console.log(JSON.stringify(result, null, 2));
  if (result.failures?.length) process.exitCode = 1;
}
if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  try {
    const dir = fileURLToPath(new URL(".", import.meta.url));
    const local = existsSync(join(dir, "project.json"));
    main(
      join(dir, local ? "project.json" : "../project.json"),
      process.argv[2],
      process.argv.slice(3),
      join(dir, local ? ".." : "../.."),
    );
  } catch (e) {
    console.error(e.message);
    process.exitCode = 2;
  }
}

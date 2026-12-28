import { readFileSync, readdirSync, existsSync, lstatSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { recommend, validate } from "./route.mjs";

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
export function evaluate(p) {
  const cases = [...resource("scenarios.json"), ...(p.scenarios ?? [])];
  const failures = [];
  for (const [text, owner, minimum, required] of cases) {
    const r = recommend(p, "codex", "cli", text);
    if (
      r.owner !== owner ||
      !(r.minimum >= minimum) ||
      !required.every((x) => r.reviewers?.includes(x))
    )
      failures.push({ text, owner, actual: r.owner, minimum, required });
  }
  return { cases: cases.length, failures };
}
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
  const { roles } = validate(p);
  const done = new Set(),
    ids = new Set();
  let next = null;
  if (
    !record.version ||
    !record.baseline ||
    !Array.isArray(record.packages) ||
    !record.packages.length
  )
    throw Error("Missing plan version, baseline or packages");
  for (const wp of record.packages) {
    if (
      !wp.id ||
      ids.has(wp.id) ||
      !Object.hasOwn(roles, wp.owner) ||
      !Array.isArray(wp.files) ||
      !wp.files.length ||
      !wp.files.every(
        (f) =>
          typeof f === "string" &&
          f &&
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
        !wp.checks.every((c) => c.result === "pass" && c.evidence) ||
        !wp.review ||
        !wp.acceptance ||
        !record.approvalReference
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
    case "evaluate":
      return evaluate(p);
    case "progress":
      return progress(p, json(args[0]));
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
              next: "Manually launch the selected provider and verify baseline.",
            }
          : {}),
      };
    }
    default:
      throw Error(
        "Use validate, doctor, list, skills, route, handoff, discover, evaluate or progress",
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

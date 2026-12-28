// Consume a single private CLI metadata response. Never start a host or print its payload.
import { readFileSync, existsSync } from "node:fs";
import { dirname, join, resolve, isAbsolute } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { skills } from "./control.mjs";

function requireShape(ok) {
  if (!ok) throw Error("Unexpected discovery response");
}

export function verifyDiscovery(project, root, host, report) {
  let records;
  let loadErrors = 0;
  if (host === "codex") {
    const data = report?.result?.data;
    requireShape(Array.isArray(data) && data.length === 1 && !report.error);
    const row = data[0];
    requireShape(
      isAbsolute(row.cwd) &&
        resolve(row.cwd) === resolve(root) &&
        Array.isArray(row.skills) &&
        Array.isArray(row.errors),
    );
    loadErrors = row.errors.length;
    records = row.skills.filter((s) => s.scope === "repo");
  } else if (host === "claude") {
    const commands = report?.response?.response?.commands;
    requireShape(
      report?.type === "control_response" &&
        report.response?.subtype === "success" &&
        Array.isArray(commands),
    );
    records = commands.filter((s) => s.source === "project");
  } else if (host === "github-copilot") {
    requireShape(Array.isArray(report));
    records = report.filter((s) => s.source === "project");
  } else throw Error("Unknown execution host");

  // Restrict output to known project IDs. Other local commands can coexist.
  const expected = Object.keys(skills(project)).sort();
  const missing = [],
    duplicate = [],
    disabled = [],
    wrongPath = [];
  for (const name of expected) {
    const matches = records.filter((s) => s.name === name);
    if (!matches.length) missing.push(name);
    if (matches.length > 1) duplicate.push(name);
    for (const row of matches) {
      // Claude's initialization response lists available commands without paths or enabled flags.
      if (host === "claude") {
        if (row.enabled === false) disabled.push(name);
        continue;
      }
      if (row.enabled !== true) disabled.push(name);
      const dir = resolve(root, ".agents", "skills", name);
      const path = host === "codex" ? join(dir, "SKILL.md") : dir;
      if (
        typeof row.path !== "string" ||
        !isAbsolute(row.path) ||
        resolve(row.path) !== path
      )
        wrongPath.push(name);
    }
  }
  return {
    host,
    expected: expected.length,
    missing,
    duplicate,
    disabled,
    wrongPath,
    loadErrors,
    passed: !(
      missing.length ||
      duplicate.length ||
      disabled.length ||
      wrongPath.length ||
      loadErrors
    ),
    scope:
      host === "claude"
        ? "Project command names only"
        : "Enabled project skill names and paths",
  };
}

if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  try {
    const dir = dirname(fileURLToPath(import.meta.url));
    const base = existsSync(join(dir, "project.json")) ? dir : dirname(dir);
    const project = JSON.parse(
      readFileSync(join(base, "project.json"), "utf8"),
    );
    const chunks = [];
    let size = 0;
    for await (const chunk of process.stdin) {
      size += chunk.length;
      requireShape(size <= 4 * 1024 * 1024);
      chunks.push(chunk);
    }
    const result = verifyDiscovery(
      project,
      dirname(base),
      process.argv[2],
      JSON.parse(Buffer.concat(chunks).toString("utf8")),
    );
    console.log(JSON.stringify(result, null, 2));
    if (!result.passed) process.exitCode = 1;
  } catch {
    console.error(
      "Expected one native skill list from codex, claude or github-copilot on stdin. Check the client format and project directory.",
    );
    process.exitCode = 2;
  }
}

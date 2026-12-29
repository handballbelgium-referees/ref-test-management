import { existsSync, lstatSync, readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { evaluate, progress, run, skills } from "./control.mjs";
import { route, validate } from "./route.mjs";
import { packet } from "./packet.mjs";

// Exercise an installed project without writing to it or contacting a provider.
export function acceptance(p, root) {
  const failures = [];
  const check = (ok, name) => {
    if (!ok) failures.push(name);
  };
  function contains(path, expected) {
    let file = root;
    for (const part of path.split("/")) {
      file = join(file, part);
      const entry = lstatSync(file, { throwIfNoEntry: false });
      if (
        !entry ||
        entry.isSymbolicLink() ||
        !(entry.isDirectory() || entry.isFile())
      )
        return false;
    }
    const stat = lstatSync(file);
    return (
      stat.isFile() &&
      stat.size <= 1024 * 1024 &&
      expected.test(readFileSync(file, "utf8").replaceAll("\r\n", "\n"))
    );
  }
  check(contains("AGENTS.md", /\S/), "Codex instructions");
  check(contains("CLAUDE.md", /^@AGENTS\.md$/m), "Claude import");
  check(
    contains(".github/copilot-instructions.md", /\(\.\.\/AGENTS\.md\)/),
    "Copilot instructions",
  );
  const names = Object.keys(skills(p));
  for (const tree of [".agents", ".claude"])
    for (const name of names) {
      const file = tree + "/skills/" + name + "/SKILL.md";
      check(
        contains(
          file,
          new RegExp(
            "^---\\nname: " +
              name +
              "\\ndescription: [^\\n]+[\\s\\S]*?\\n---\\n",
          ),
        ),
        file,
      );
    }

  const { routes } = validate(p);
  if (routes.observability && routes.incident &&
      routes.incident.slice(2).includes(routes.observability[0])) {
    const r = route(p, "codex", "cloud", ["observability", "incident"]);
    check(r.assignments?.some(a => a.role === r.owner && a.duty === "reviewer" &&
      a.independentOfOwner && a.access === "read-only"), "independent incident review");
  }
  const report = evaluate(p);
  check(report.failures.length === 0, "labeled routing scenarios");
  for (const host of Object.keys(report.byHost)) {
    const handoff = run(
      p,
      "handoff",
      [host, "cli", "review permission changes"],
      root,
    );
    check(
      handoff.owner === "code-reviewer" &&
        handoff.risk === "R4" &&
        handoff.assignments?.every((a) => a.access === "read-only") &&
        handoff.reviewers?.includes("security-reviewer") &&
        handoff.approval.startsWith("Unverified"),
      host + " read-only review",
    );
    if (report.eligible) {
      const snapshot = packet(p, {
        PROVIDER: host,
        SURFACE: "cli",
        TASK: "review privacy",
        WORK_ITEM: "1",
        PACKAGE: "2/2",
        STATUS: "blocked",
        GITHUB_SHA: "a".repeat(40),
      });
      check(
        snapshot.next.startsWith("Stop") &&
          snapshot.authority.startsWith("None"),
        host + " blocked package",
      );
    }
  }

  const record = {
    version: "synthetic", recordVersion: 2,
    baseline: "a".repeat(40),
    packages: [
      {
        id: "WP1",
        owner: "implementer", routeTags: ["feature"], risk: "R4",
        access: "approved-write", writePaths: ["sample.txt"], recoveryRequired: false,
        requiredReviews: ["code-reviewer", "test-strategist"],
        reviews: ["code-reviewer", "test-strategist"].map(role => ({
          role, requestedRole: role, independent: true, outcome: "accepted",
          authorReference: "author", reviewerReference: "peer-" + role,
        })),
        files: ["sample.txt"],
        after: [],
        status: "verified",
        checks: [{ id: "sample", result: "pass", evidence: "synthetic" }],
        review: "synthetic",
        acceptance: "synthetic",
      },
      {
        id: "WP2",
        owner: "code-reviewer",
        access: "read-only",
        risk: "R3",
        requiredReviews: [], routeTags: ["review"], recoveryRequired: false,
        files: [],
        writePaths: [],
        after: ["WP1"],
        status: "blocked",
      },
    ],
  };
  let rejected = false;
  try {
    progress(p, record);
  } catch {
    rejected = true;
  }
  check(rejected, "missing approval reference must stop verification");
  const state = progress(p, { ...record, approvalReference: "synthetic" });
  check(state.assurance === "current", "current record");
  const legacy = { ...record, recordVersion: undefined, approvalReference: "synthetic",
    packages: [{ ...record.packages[0], recoveryRequired: undefined }] };
  check(progress(p, legacy).assurance === "historical-only", "historical record");
  check(
    state.next === "WP2" && state.status === "blocked",
    "sequential progress",
  );
  return {
    project: p.name,
    skills: names.length,
    scenarios: report.cases,
    hosts: Object.keys(report.byHost),
    failures,
    liveVerification:
      "Manual checks required for discovery, approvals, model identity and independent review.",
  };
}
if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  try {
    const dir = dirname(fileURLToPath(import.meta.url));
    const base = existsSync(join(dir, "project.json"))
      ? dir
      : resolve(dir, "..");
    const result = acceptance(
      JSON.parse(readFileSync(join(base, "project.json"), "utf8")),
      dirname(base),
    );
    console.log(JSON.stringify(result, null, 2));
    if (result.failures.length) process.exitCode = 1;
  } catch {
    console.error(
      "Acceptance check failed. Verify the installed project files and configuration.",
    );
    process.exitCode = 2;
  }
}

import { readFileSync } from "node:fs";
import { pathToFileURL } from "node:url";
import { route, validate } from "./route.mjs";

// A GitHub run is a progress report. It cannot provide approval or evidence.
export function packet(project, input) {
  const {
    PROVIDER: host,
    SURFACE: surface,
    TASK: task,
    WORK_ITEM: item,
    PACKAGE: sequence,
    STATUS: status,
    GITHUB_SHA: revision,
  } = input;
  const { routes } = validate(project);
  if (
    !["codex", "claude", "github-copilot"].includes(host) ||
    !["cli", "ide", "cloud", "github.com"].includes(surface) ||
    (surface === "github.com" && host !== "github-copilot")
  )
    throw Error("Invalid execution host or surface");
  if (
    typeof task !== "string" ||
    task.length > 200 ||
    !/^[a-z][a-z0-9-]*( [a-z][a-z0-9-]*)*$/.test(task)
  )
    throw Error("Use space-separated project tags only");
  const tags = task.split(" ");
  if (
    new Set(tags).size !== tags.length ||
    !tags.every((t) => Object.hasOwn(routes, t))
  )
    throw Error("Unknown or duplicate task tag");
  if (
    typeof item !== "string" ||
    typeof sequence !== "string" ||
    typeof revision !== "string" ||
    !/^[1-9]\d{0,8}$/.test(item) ||
    !/^[1-9]\d{0,3}\/[1-9]\d{0,3}$/.test(sequence) ||
    !["pending", "blocked", "reported-complete"].includes(status) ||
    !/^[a-f0-9]{40}$/.test(revision)
  )
    throw Error("Invalid work item, package, status or revision");
  const [current, total] = sequence.split("/").map(Number);
  if (current > total) throw Error("Package exceeds total");
  const result = route(project, host, surface, tags);
  if (result.state !== "advisory-only") throw Error("Routing checks failed");
  // Never project free-form project text, check commands or approval data into an artifact.
  return {
    revision,
    workItem: Number(item),
    progress: { current, total, status },
    authority:
      "None. Check the original plan, exact package, approval, scope, revision and separate Git permissions.",
    next:
      status === "blocked"
        ? "Stop and resolve the blocker."
        : status === "reported-complete"
          ? "Verify checks and independent review before advancing."
          : "Check predecessors, picker and included usage before manual launch.",
    host,
    surface,
    tags,
    risk: result.risk,
    owner: result.owner,
    separateReviewerRequired: result.separateReviewerRequired,
    reviewRequirement: result.reviewRequirement,
    requiresHostCheck: true,
    assignments: result.assignments.map(
      ({ role, duty, access, tier, model, source, independentOfOwner }) => ({
        role,
        duty,
        ...(independentOfOwner ? { independentOfOwner: true } : {}),
        access,
        tier,
        model,
        source,
        ...(source === "selection-benchmark" ? {
          evidenceLevel: 2,
          attribution: "host-accepted-selection",
          runtimeVerified: false,
        } : {}),
      }),
    ),
  };
}

if (
  process.argv[1] &&
  import.meta.url === pathToFileURL(process.argv[1]).href
) {
  try {
    const project = JSON.parse(readFileSync(process.argv[2], "utf8"));
    console.log(JSON.stringify(packet(project, process.env), null, 2));
  } catch {
    console.error(
      "Handoff rejected. Check project evaluation, provider, task tags and work package fields.",
    );
    process.exitCode = 2;
  }
}

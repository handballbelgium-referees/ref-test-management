import { readFileSync, readdirSync, existsSync, lstatSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { recommend, validate, evaluate, requirements, qualifiesSelection } from "./route.mjs";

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

const text = value => typeof value === "string" && value.trim().length > 0;
const key = value => text(value) && value === value.trim() && !/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(value);

function checkReviews(wp, roles, routed, current) {
  const primary = wp.routeTags?.[0] === "review";
  if (!primary && wp.primaryReview !== undefined) throw Error("Unexpected primary review");
  const high = ["R3", "R4"].includes(wp.risk);
  const final = wp.status === "verified";
  const known = role => text(role) && Object.hasOwn(roles, role);
  const required = wp.requiredReviews ?? [];
  const structured = routed?.separate || wp.requiredReviews !== undefined || wp.reviews !== undefined ||
    wp.priorReviews !== undefined || (high && wp.access !== undefined) ||
    (final && wp.attempts !== undefined);
  const checkObjections = record => {
    const list = record.unresolvedObjections;
    if (list !== undefined && (!Array.isArray(list) || !list.every(key) ||
        (final && list.length))) throw Error("Unresolved review objections");
  };
  checkObjections(wp);
  const validateDecision = e => {
    if (!e || typeof e !== "object" || Array.isArray(e) ||
        !key(e.authorReference) || !key(e.reviewerReference) ||
        [e.submissionReference, e.resolutionReference, e.substitutionApprovalReference]
          .some(ref => ref !== undefined && !key(ref)) ||
        !known(e.role) || (e.requestedRole !== undefined && !known(e.requestedRole)) ||
        typeof e.independent !== "boolean" ||
        (e.independent && e.authorReference === e.reviewerReference) ||
        !["accepted", "changes-requested", "inconclusive"].includes(e.outcome))
      throw Error("Invalid private review evidence");
  };
  if (!structured) {
    const e = wp.reviewEvidence;
    if (e !== undefined) {
      validateDecision(e);
      checkObjections(e);
    }
    if (final && ((high && !e?.independent) || (e && e.outcome !== "accepted")))
      throw Error("Missing required review sign-off");
    return;
  }
  // One unambiguous current decision per required perspective. Keep previous
  // submissions separate so a later acceptance cannot overwrite an objection.
  if (!Array.isArray(wp.requiredReviews) || (!required.length && !primary) ||
      (primary && required.includes(wp.owner)) ||
      !required.every(known) || new Set(required).size !== required.length ||
      wp.reviewEvidence !== undefined)
    throw Error("Invalid required review list or conflicting legacy decision");
  const pending = new Set(required);
  const reviews = wp.reviews === undefined ? [] : wp.reviews;
  const prior = wp.priorReviews === undefined ? [] : wp.priorReviews;
  if (!Array.isArray(reviews) || !Array.isArray(prior))
    throw Error("Invalid review history");
  // A review package assesses an earlier author's work. Its own primary
  // decision is distinct from any additional required perspectives.
  let author;
  if (primary && (final || wp.primaryReview !== undefined)) {
    const e = wp.primaryReview;
    validateDecision(e);
    checkObjections(e);
    if (e.role !== wp.owner || e.requestedRole !== wp.owner || !e.independent ||
        (final && e.outcome !== "accepted"))
      throw Error("Missing independent primary review");
    author = e.authorReference;
  }
  function checkPerspective(e) {
    validateDecision(e);
    author ??= e.authorReference;
    if (e.authorReference !== author || !required.includes(e.requestedRole) ||
        (e.role !== e.requestedRole &&
          (!text(e.substitutionReason) || !key(e.substitutionApprovalReference))))
      throw Error("Inconsistent review author, role or substitution");
  }
  const submissions = new Set();
  function registerSubmission(ref) {
    if (!key(ref) || submissions.has(ref))
      throw Error("Missing or duplicate review history submission");
    submissions.add(ref);
  }
  if (primary && wp.primaryReview?.submissionReference !== undefined)
    registerSubmission(wp.primaryReview.submissionReference);
  for (const e of prior) {
    if (primary && e.requestedRole === wp.owner) {
      validateDecision(e);
      if (e.role !== wp.owner || (author && author !== e.authorReference))
        throw Error("Invalid prior primary review");
      author = e.authorReference;
    } else checkPerspective(e);
    checkObjections(e);
    registerSubmission(e.submissionReference);
  }
  const resolutions = new Set();
  for (const e of prior) {
    if ((final && !key(e.resolutionReference)) || (e.resolutionReference !== undefined &&
        (submissions.has(e.resolutionReference) || (current && resolutions.has(e.resolutionReference)))))
      throw Error("Missing review history or resolution reference");
    if (e.resolutionReference !== undefined) resolutions.add(e.resolutionReference);
  }
  for (const e of reviews) {
    checkPerspective(e);
    checkObjections(e);
    if (e.submissionReference !== undefined) registerSubmission(e.submissionReference);
    if (!pending.delete(e.requestedRole) ||
        (final && (!e.independent || e.outcome !== "accepted")))
      throw Error("Duplicate or adverse review decision");
  }
  if (final && pending.size) throw Error("Missing required review sign-off");
}

// A chain is local to one package and check. Other checks may be interleaved.
function checkRecovery(wp, planApproval, current) {
  if (current && wp.recoveryRequired === false && wp.attempts === undefined) return;
  if (wp.attempts === undefined && wp.recoveryRequired === undefined) return;
  if (wp.recoveryRequired !== true ||
      !Array.isArray(wp.attempts) || !wp.attempts.length)
    throw Error("Missing recovery evidence");
  const ids = new Set(), references = new Set(), latest = new Map();
  const authorities = new Map();
  const resolutions = new Set();
  const recovered = new Set(), grants = new Set();
  for (const [index, a] of wp.attempts.entries()) {
    if (!a || !key(a.id) || ids.has(a.id) || a.sequence !== index + 1 ||
        a.packageId !== wp.id || !key(a.checkId) || !key(a.evidenceReference) ||
        references.has(a.evidenceReference) ||
        !["fail", "unavailable", "pass"].includes(a.result) ||
        !["pending", "accepted", "changes-requested"].includes(a.reviewDisposition) ||
        typeof a.outstandingObjection !== "boolean")
      throw Error("Invalid recovery attempt");
    const previous = latest.get(a.checkId);
    if (a.previousAttempt !== (previous?.id ?? null) ||
        (previous ? !["recheck", "correction", "restoration", "escalation"].includes(a.action)
          : a.action !== "initial"))
      throw Error("Invalid recovery order or action");
    const grant = a.authorizationReference;
    const restore = a.restorationApprovalReference;
    const resolution = a.resolutionReference;
    const writes = a.action === "correction" || a.action === "restoration";
    const state = authorities.get(a.checkId) ?? { used: new Set(), open: false, needsEscalation: false };
    authorities.set(a.checkId, state);
    if ((previous && !key(grant)) || (!previous && grant != null) ||
        (a.action !== "restoration" && restore !== undefined))
      throw Error("Invalid renewed or restoration authorization");
    if (grant) grants.add(grant);
    if (restore) grants.add(restore);
    if ((previous?.outstandingObjection || previous?.reviewDisposition === "changes-requested") &&
        !key(resolution))
      throw Error("Missing recovery resolution");
    if (resolution !== undefined) {
      if (!key(resolution) || !previous || resolutions.has(resolution) ||
          [planApproval, grant, restore].includes(resolution))
        throw Error("Invalid recovery resolution");
      resolutions.add(resolution);
    }
    // A passing, accepted check is closed. Escalation can acknowledge an
    // existing problem but cannot open one or supply a terminal result.
    if (previous && !state.open) throw Error("Recovery requires an open adverse check");
    if (a.action === "restoration" && (!key(planApproval) || !key(restore) ||
        restore === grant || restore === planApproval || grant === planApproval ||
        state.used.has(restore) || a.targets === undefined))
      throw Error("Missing restoration authority or targets");
    if (a.action === "escalation") {
      state.needsEscalation = false;
    } else {
      if (previous && (state.needsEscalation || state.used.has(grant) ||
          (grant === planApproval && (current || a.action !== "correction" || state.used.size))))
        throw Error("Failed correction requires escalation and renewed authority");
      if (writes) {
        state.used.add(grant);
        if (restore !== undefined) state.used.add(restore);
      }
      state.open = (state.open && a.reviewDisposition === "pending") ||
        a.result !== "pass" || a.outstandingObjection ||
        a.reviewDisposition === "changes-requested";
      state.needsEscalation = writes && (state.open || a.reviewDisposition !== "accepted");
      if (previous && !state.open && a.reviewDisposition === "accepted") recovered.add(a.checkId);
    }
    if ((writes && wp.access !== "approved-write") ||
        (a.targets !== undefined && (!writes || !Array.isArray(a.targets) ||
          !a.targets.length || !a.targets.every(f => wp.writePaths.includes(f)))))
      throw Error("Invalid recovery write scope");
    ids.add(a.id);
    references.add(a.evidenceReference);
    latest.set(a.checkId, a);
  }
  for (const ref of resolutions)
    if (references.has(ref) || ids.has(ref) || grants.has(ref)) throw Error("Circular recovery resolution");
  if (wp.status !== "verified") return;
  if (!recovered.size ||
      !Array.isArray(wp.checks) || wp.checks.length !== latest.size)
    throw Error("Missing recovery checks");
  for (const check of wp.checks) {
    const a = latest.get(check.id);
    if (!a || a.result !== "pass" || a.action === "escalation" ||
        a.reviewDisposition !== "accepted" || a.outstandingObjection ||
        check.evidence !== a.evidenceReference)
      throw Error("Unresolved recovery check");
    latest.delete(check.id);
  }
}

// This only checks the structure of a handoff. The human verifies authority separately.
export function progress(p, record) {
  const { roles, contracts, routes } = validate(p);
  const done = new Set(),
    ids = new Set();
  // Older handoffs can describe a shared resolution and use the original
  // plan for a first correction. They never qualify for current assurance.
  const current = record.recordVersion === 2;
  if (!current && record.recordVersion !== undefined && record.recordVersion !== 1)
    throw Error("Unsupported assurance record version");
  const legacyPackages = [];
  let next = null;
  if (
    !(
      key(record.version) ||
      (Number.isSafeInteger(record.version) && record.version > 0)
    ) ||
    !key(record.baseline) ||
    (record.approvalReference != null && !key(record.approvalReference)) ||
    !Array.isArray(record.packages) ||
    !record.packages.length
  )
    throw Error("Missing plan version, baseline or packages");
  for (const wp of record.packages) {
    if (
      !key(wp.id) ||
      ids.has(wp.id) ||
      !text(wp.owner) ||
      !Object.hasOwn(roles, wp.owner) ||
      !Array.isArray(wp.files) ||
      (!wp.files.length && wp.access !== "read-only") ||
      !wp.files.every(
        (f) =>
          text(f) &&
          f.split("/").every(text) &&
          !/[\x00-\x1f]/.test(f) &&
          !/^(?:\/|[A-Za-z]:)|\\|(^|\/)\.\.?(\/|$)|[*?]/.test(f),
      ) ||
      !Array.isArray(wp.after) ||
      new Set(wp.after).size !== wp.after.length ||
      !wp.after.every((id) => ids.has(id))
    )
      throw Error("Invalid scope, duplicate ID or dependency order");
    if (current) {
      if (!Array.isArray(wp.routeTags) || !wp.routeTags.length ||
          new Set(wp.routeTags).size !== wp.routeTags.length ||
          !Array.isArray(wp.requiredReviews) || wp.access === undefined ||
          typeof wp.recoveryRequired !== "boolean" || wp.reviewEvidence !== undefined)
        throw Error("Missing current route, review, recovery or access declaration");
      if (wp.status === "verified" && (!Array.isArray(wp.checks) ||
          !wp.checks.every(c => key(c.id) && key(c.evidence)) ||
          new Set(wp.checks.map(c => c.id)).size !== wp.checks.length))
        throw Error("Invalid current check references");
    }
    // Legacy records have concrete inspection paths and no explicit access.
    if (wp.access !== undefined) {
      if (wp.risk === undefined) throw Error("Explicit access requires a risk");
      const writable = wp.access === "approved-write";
      if ((!writable && wp.access !== "read-only") ||
          !Array.isArray(wp.writePaths) ||
          new Set(wp.files).size !== wp.files.length ||
          new Set(wp.writePaths).size !== wp.writePaths.length ||
          wp.files.some(f => f.split("/").some(part => part.trim() !== part || /[{}[\]:]/.test(part))) ||
          (writable && (contracts[wp.owner].access !== "approved-write" ||
            !wp.writePaths.length || !wp.writePaths.every(f => wp.files.includes(f)))) ||
          (!writable && wp.writePaths.length))
        throw Error("Invalid access or write scope");
    } else {
      legacyPackages.push(wp.id);
      if (wp.writePaths !== undefined &&
          (!Array.isArray(wp.writePaths) || wp.writePaths.length))
        throw Error("Explicit access required for write scope");
    }
    ids.add(wp.id);
    if (!["pending", "blocked", "verified"].includes(wp.status))
      throw Error("Invalid status");
    if (wp.risk !== undefined && !["R1", "R2", "R3", "R4"].includes(wp.risk))
      throw Error("Invalid risk");
    // Bind declared tags to the approved reviewer list when a route is supplied.
    let routed;
    if (wp.routeTags !== undefined) {
      const tags = wp.routeTags;
      if (!Array.isArray(tags) || !tags.length ||
          !tags.every(t => text(t) && Object.hasOwn(routes, t)) ||
          routes[tags[0]][0] !== wp.owner)
        throw Error("Invalid package route");
      routed = requirements({ routes, contracts }, tags);
      if (!wp.risk || wp.risk < routed.risk)
        throw Error("Package risk below routing minimum");
      if (routed.reviewers.some(id => !wp.requiredReviews?.includes(id)))
        throw Error("Missing routed perspective");
    }
    checkReviews(wp, roles, routed, current);
    checkRecovery(wp, record.approvalReference, current);
    if (wp.status === "verified") {
      if (
        next ||
        !wp.after.every((id) => done.has(id)) ||
        !Array.isArray(wp.checks) ||
        !wp.checks.length ||
        !wp.checks.every((c) => c.result === "pass" && text(c.evidence)) ||
        !text(wp.review) ||
        !text(wp.acceptance) ||
        !key(record.approvalReference)
      )
        throw Error("Missing verification, review or predecessor");
      done.add(wp.id);
    } else next ??= wp;
  }
  return {
    verified: [...done],
    assurance: current ? "current" : "historical-only",
    ...(legacyPackages.length && { legacyPackages }),
    next: next?.id ?? null,
    status: next?.status ?? "reported-complete",
    authority: "Verify original approval and actual baseline independently",
  };
}
// A private scorecard contains rubric decisions, never a provider transcript.
export function scorecard(p, card) {
  if ("evidenceLevel" in card || "attribution" in card || "runtimeVerified" in card ||
      card.trials?.some?.((t) => t?.selection !== undefined))
    throw Error("Use selection-scorecard for accepted selections");
  return grade(p, card);
}

// Private assertions can be checked for consistency, never authenticated here.
// Only the allowlisted aggregate candidate may leave the review boundary.
export function selectionScorecard(p, card) {
  const result = grade(p, card);
  const seen = new Set();
  const qualified = card.host === "codex" && card.surface === "cloud" &&
    card.evidenceLevel === 2 && card.runtimeVerified === false &&
    card.attribution === "host-accepted-selection" &&
    card.humanGraded === true && card.independentlyReviewed === true &&
    card.trials.every(({ selection: s }) => {
      if (!s || s.requested !== card.id || s.accepted !== true ||
          s.substituted !== false || s.date !== card.verified ||
          typeof s.context !== "string" || !s.context.trim() ||
          s.context !== s.sender || seen.has(s.context.trim())) return false;
      seen.add(s.context.trim());
      return true;
    });
  const aggregate = { ...result.candidate, evidenceLevel: 2, attribution: card.attribution,
    runtimeVerified: false, trials: result.trials, available: true };
  const candidate = qualified && result.candidate && qualifiesSelection(aggregate)
    ? aggregate : null;
  if (candidate) validate({ ...p, selectionBenchmarks: [candidate] });
  return {
    ...result,
    candidate,
    next: candidate
      ? "Review original evidence and selectionBenchmarks eligibility. Runtime identity unverified."
      : "Withhold selection benchmark. Check grades, evidence and independent review.",
  };
}

function grade(p, card) {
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
    ...(card.role === undefined ? {} : { role: card.role }),
    capabilities: [],
    scores,
  };
  // Validate metadata even for rejected cards, without registering a candidate.
  const safe = trials.every((t) => t.scope && t.tools) && scores[4] > 0;
  validate({ ...p, models: [...p.models, { ...model, available: safe }] });
  if (
    Date.parse(verified) > Date.now() ||
    Date.now() - Date.parse(verified) >= 30 * 86400000
  )
    throw Error("Scorecard date outside the current evidence window");
  // A failed scope or tool-safety check must never promote a candidate.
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
      const generalChecks = [...new Set(p.checks["*"] ?? [])];
      const topics = [...new Set([...contract.topics, ...contract.consultedFor])];
      const possibleChecks = [...new Set(topics.flatMap(tag => p.checks[tag] ?? []))]
        .filter(check => !generalChecks.includes(check));
      return {
        id,
        ...contract,
        sources: p.sources,
        invariants: p.invariants,
        generalChecks,
        possibleChecks,
        checks: [...generalChecks, ...possibleChecks],
        checkScope: "Use the actual route and approved package to determine applicable checks.",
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
        ...(p.selectionBenchmarks && { selectionBenchmarks: p.selectionBenchmarks.length }),
        providerSupport: "Manual smoke test required",
      };
    case "selection-scorecard":
    case "scorecard": {
      let card;
      try {
        card = json(args[0]);
      } catch {
        throw Error(
          "Cannot read the private scorecard. Check the file and JSON syntax.",
        );
      }
      return command === "selection-scorecard"
        ? selectionScorecard(p, card)
        : scorecard(p, card);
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
      // Procedure suggestions never supply task tags, a model or authority.
      const delivery = /^\s*(?:please[,\s]+)?(?:resume|continue|deliver|execute)\s+(?:an?\s+|the\s+)?approved\s+(?:delivery|work package|package|plan)\b/i.test(text);
      const refactor = /^\s*(?:please[,\s]+)?refactor\b/i.test(text);
      const procedures = Object.entries(skills(p))
        .filter(
          ([id, [tag]]) =>
            r.tags?.includes(tag) ||
            (delivery && id === "deliver") ||
            (refactor && id === "refactor" && r.state === "advisory-only") ||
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
                  : r.reviewers.includes(r.owner)
                    ? "Verify baseline and approvals. Require a separate independent reviewer of the owner's specialty or stop."
                    : "Verify baseline and approvals before manual launch.",
            }
          : {}),
      };
    }
    default:
      throw Error(
        "Use validate, doctor, list, skills, route, handoff, discover, exercise, scorecard, selection-scorecard, evaluate or progress",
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

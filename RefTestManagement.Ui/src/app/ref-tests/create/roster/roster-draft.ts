import { rosterProblems, type RosterContact, type RosterProblem } from './roster-validation';

export interface RosterCandidate extends RosterContact {
  readonly key: string;
  /** One-based source position, retained even when the displayed order changes. */
  readonly position: number;
  readonly source?: string;
  readonly pristine?: boolean;
}

type ReviewedRow = Readonly<RosterContact & { key: string }>;
export interface RosterResolution {
  readonly code: 'ROSTER_SHARED_MAILBOX' | 'ROSTER_NAMESAKE';
  readonly rows: readonly ReviewedRow[];
  /** A server refusal must reopen a local decision, even if its key set happens to match. */
  readonly review?: symbol;
}

export interface RosterServerReview {
  readonly rows: readonly ReviewedRow[];
  readonly problems: readonly RosterProblem[];
  readonly revision: symbol;
}

export interface RosterDraft {
  readonly rows: readonly RosterCandidate[];
  readonly capacity: number;
  readonly resolutions?: readonly RosterResolution[];
  readonly server?: RosterServerReview;
  /** Source restrictions stay attached to the original row through contact edits. */
  readonly blocked?: readonly RosterProblem[];
}

export interface RosterSelection {
  readonly rows: readonly Readonly<RosterCandidate>[];
  readonly resolutions: readonly RosterResolution[];
  readonly server?: RosterServerReview;
}

export interface RosterIssue extends RosterProblem {
  readonly resolution?: RosterResolution;
  readonly confirmed: boolean;
}

function snapshot({ key, firstName, lastName, email }: ReviewedRow): ReviewedRow {
  return Object.freeze({ key, firstName: firstName.trim(), lastName: lastName.trim(), email: email.trim() });
}

function sameContact(a: ReviewedRow, b?: ReviewedRow): boolean {
  return !!b && a.firstName === b.firstName.trim() && a.lastName === b.lastName.trim() && a.email === b.email.trim();
}

export function serverReview(rows: readonly ReviewedRow[], problems: readonly RosterProblem[]): RosterServerReview {
  return Object.freeze({
    revision: Symbol(),
    rows: Object.freeze(rows.map(snapshot)),
    problems: Object.freeze(problems.map(({ code, keys }) => Object.freeze({ code, keys: Object.freeze([...keys]) }))),
  });
}

export function rosterRows(rows: readonly RosterCandidate[]): RosterCandidate[] {
  return rows.filter(row => !row.pristine || row.firstName || row.lastName || row.email);
}

function restricted(problem: RosterProblem): boolean {
  return problem.code === 'ROSTER_INVALID_BINDING' || problem.code === 'ROSTER_REPEATED_SOURCE' ||
    problem.code === 'ROSTER_INVALID_KEY';
}

/** Reconcile runtime differences only while the affected contacts still match the submission. */
function reconcile(rows: readonly RosterCandidate[], byKey: Map<string, RosterCandidate>, server?: RosterServerReview) {
  const local = rosterProblems(rows);
  if (!server) return { local, authoritative: [] };
  const unchanged = new Set(server.rows.filter(row => sameContact(row, byKey.get(row.key))).map(row => row.key));
  const exact = unchanged.size === rows.length && rows.length === server.rows.length;
  const authoritative = server.problems.filter(problem =>
    !restricted(problem) && problem.keys.length > 0 && problem.keys.every(key => unchanged.has(key)));
  // A local conflict can disappear entirely under server casing rules. In that case the
  // submitted acknowledgement was invalid and cannot be sent again on the same roster.
  const invalidResolution = exact && server.problems.some(problem => problem.code === 'ROSTER_INVALID_RESOLUTION');
  return {
    local: local.filter(problem => problem.code === 'ROSTER_INVALID_CONTACT' ||
      (!invalidResolution && !authoritative.some(serverProblem =>
        problem.keys.length === serverProblem.keys.length &&
        problem.keys.every(key => serverProblem.keys.includes(key))))),
    authoritative,
  };
}

function decision(problem: RosterProblem, byKey: Map<string, RosterCandidate>, review?: symbol): RosterResolution | undefined {
  const { code, keys } = problem;
  if (code !== 'ROSTER_SHARED_MAILBOX' && code !== 'ROSTER_NAMESAKE') return;
  return Object.freeze({ code, rows: Object.freeze(keys.map(key => snapshot(byKey.get(key)!))), review });
}

export function sameDecision(a: RosterResolution, b: RosterResolution): boolean {
  if (a.code !== b.code || a.review !== b.review || a.rows.length !== b.rows.length) return false;
  const current = new Map(b.rows.map(row => [row.key, row]));
  return a.rows.every(row => sameContact(row, current.get(row.key))) && new Set(a.rows.map(r => r.key)).size === b.rows.length;
}

/** One status per candidate. Overlapping conflicts never inflate the totals. */
export function reviewRoster(draft: RosterDraft, skipped: ReadonlySet<string> = new Set()) {
  const candidates = rosterRows(draft.rows);
  const rows = candidates.filter(row => !skipped.has(row.key));
  const byKey = new Map(rows.map(row => [row.key, row]));
  const invalidInput = new Set(candidates.map(row => row.key)).size !== candidates.length ||
    candidates.some(row => !row.key.trim() || !Number.isSafeInteger(row.position) || row.position < 1);
  const limits = !Number.isInteger(draft.capacity) || draft.capacity < 1 || draft.capacity > 200 ||
    !rows.length || rows.length > draft.capacity;
  const { local, authoritative } = reconcile(rows, byKey, draft.server);
  const restrictions = [...(draft.blocked ?? []), ...(draft.server?.problems.filter(restricted) ?? [])];
  const issues = new Map<string, RosterIssue[]>();
  const resolutions: RosterResolution[] = [];

  function add(problem: RosterProblem, review?: symbol) {
    const resolution = decision(problem, byKey, review);
    const confirmed = !!resolution && !!draft.resolutions?.some(previous => sameDecision(previous, resolution));
    if (confirmed) resolutions.push(resolution);
    const issue = { ...problem, resolution, confirmed };
    for (const key of problem.keys) {
      const current = issues.get(key);
      if (current) current.push(issue);
      else issues.set(key, [issue]);
    }
  }

  for (const problem of local) add(problem);
  for (const problem of authoritative) add(problem, draft.server?.revision);
  for (const problem of restrictions) {
    const keys = problem.keys.filter(key => byKey.has(key));
    if (keys.length && (keys.length > 1 || problem.code !== 'ROSTER_REPEATED_SOURCE')) {
      add({ code: problem.code, keys });
    }
  }

  const totals = { accepted: 0, invalid: 0, unresolved: 0, skipped: 0 };
  const entries = candidates.map((row, index) => {
    const problems = issues.get(row.key) ?? [];
    const state = skipped.has(row.key) ? 'skipped'
      : problems.some(p => p.code === 'ROSTER_INVALID_CONTACT' || p.code === 'ROSTER_INVALID_BINDING' ||
          p.code === 'ROSTER_INVALID_KEY') ? 'invalid'
      : problems.some(p => !p.confirmed) ? 'unresolved' : 'accepted';
    totals[state]++;
    return { row, index, state, problems };
  });
  const blocked = invalidInput || restrictions.some(problem => !problem.keys.length);
  const canApply = !blocked && !limits && !totals.invalid && !totals.unresolved;
  return { entries, totals, blocked, limits, canApply, resolutions };
}

/** Return a detached replacement. Never carry skipped contacts or stale review values into it. */
export function applyRoster(draft: RosterDraft, skipped?: ReadonlySet<string>): RosterSelection | null {
  const review = reviewRoster(draft, skipped);
  if (!review.canApply) return null;
  const rows = review.entries.filter(entry => entry.state === 'accepted').map(({ row }) =>
    Object.freeze({ ...snapshot(row), position: row.position, ...(row.source ? { source: row.source } : {}) }));
  const current = new Map(rows.map(row => [row.key, row]));
  let server = draft.server;
  if (server) {
    const retained = server.rows.filter(row => sameContact(row, current.get(row.key)));
    if (retained.length !== rows.length || retained.length !== server.rows.length) {
      const keys = new Set(retained.map(row => row.key));
      const problems = server.problems.filter(problem =>
        problem.keys.length > 0 && problem.keys.every(key => keys.has(key)));
      server = problems.length ? Object.freeze({
        ...server, rows: Object.freeze(retained), problems: Object.freeze(problems),
      }) : undefined;
    }
  }
  return Object.freeze({
    rows: Object.freeze(rows),
    resolutions: Object.freeze(review.resolutions),
    ...(server ? { server } : {}),
  });
}

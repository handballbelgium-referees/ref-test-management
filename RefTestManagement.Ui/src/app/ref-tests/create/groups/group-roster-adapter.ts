import type { GroupRosterInput } from '../../../../../graphql/generated';
import type { GroupItem } from '../../../participant-groups/participant-group-data';
import type { MemberPick } from '../../../participant-groups/participant-group-members';
import {
  reviewRoster, rosterRows, type RosterDraft, type RosterSelection,
} from '../roster/roster-draft';
import type { RosterProblem } from '../roster/roster-validation';

export interface GroupBinding {
  readonly group: GroupItem;
  readonly memberId: string;
  readonly memberVersion: string;
  readonly expiresAtUtc: string;
  /** One-based group position, independent of order in the exam draft. */
  readonly position: number;
}

export interface GroupRosterDraft extends RosterDraft {
  readonly bindings: ReadonlyMap<string, GroupBinding>;
}

export interface GroupRosterSelection extends RosterSelection {
  readonly bindings: ReadonlyMap<string, GroupBinding>;
}

export interface GroupBatch {
  readonly group: GroupItem;
  readonly picks: readonly MemberPick[];
}

export const proposalLimits = { groups: 20, rows: 1000 } as const;

export function proposedCount(batches: ReadonlyMap<string, GroupBatch>): number {
  let total = 0;
  for (const batch of batches.values()) total += batch.picks.length;
  return total;
}

/** Apply the proposal limits to this picker operation only. The draft has its own final capacity. */
export function canSelect(batches: ReadonlyMap<string, GroupBatch>, group: GroupItem, count: number): boolean {
  const prior = batches.get(group.id);
  return count >= 0 && count <= group.count && (!!prior || batches.size < proposalLimits.groups) &&
    proposedCount(batches) - (prior?.picks.length ?? 0) + count <= proposalLimits.rows;
}

export function proposeRoster(draft: GroupRosterDraft, batches: ReadonlyMap<string, GroupBatch>): GroupRosterDraft {
  const rows = rosterRows(draft.rows);
  const bindings = new Map(draft.bindings);
  const blocked: RosterProblem[] = [...(draft.blocked ?? [])];
  for (const [key, binding] of draft.bindings) {
    const current = batches.get(binding.group.id)?.group;
    if (current && (current.version !== binding.group.version || current.count !== binding.group.count)) {
      blocked.push({ code: 'ROSTER_INVALID_BINDING', keys: [key] });
    }
  }
  for (const { group, picks } of batches.values()) {
    for (const { member, position } of [...picks].sort((a, b) => a.position - b.position)) {
      const key = crypto.randomUUID();
      const { firstName, lastName, email, id: memberId, version: memberVersion, expiresAtUtc } = member;
      rows.push({ key, position, source: group.name, firstName, lastName, email });
      bindings.set(key, { group, memberId, memberVersion, expiresAtUtc, position });
    }
  }
  return { ...draft, rows, bindings, blocked };
}

/** A local edit never breaks the binding to the original member, even if all contact fields change. */
export function groupRosterDraft(draft: GroupRosterDraft): RosterDraft {
  const { bindings, ...neutral } = draft;
  const blocked: RosterProblem[] = [...(draft.blocked ?? [])];
  const repeated = new Map<string, string[]>();
  const keys = new Set(rosterRows(draft.rows).map(row => row.key));
  for (const [key, item] of bindings) {
    if (!keys.has(key)) {
      blocked.push({ code: 'ROSTER_INVALID_BINDING', keys: [] });
      continue;
    }
    if (!item.group.id || !item.group.version || !item.memberId || !item.memberVersion ||
        !Number.isInteger(item.position) || item.position < 1 || item.position > item.group.count ||
        !(Date.parse(item.expiresAtUtc) > Date.now())) {
      blocked.push({ code: 'ROSTER_INVALID_BINDING', keys: [key] });
    }
    const identity = item.group.id + '/' + item.memberId;
    const matches = repeated.get(identity);
    if (matches) matches.push(key);
    else repeated.set(identity, [key]);
  }
  for (const keys of repeated.values()) {
    if (keys.length > 1) blocked.push({ code: 'ROSTER_REPEATED_SOURCE', keys });
  }
  return { ...neutral, blocked };
}

export function selectedRoster(draft: GroupRosterDraft, result: RosterSelection): GroupRosterSelection {
  const bindings = new Map<string, GroupBinding>();
  for (const row of result.rows) {
    const binding = draft.bindings.get(row.key);
    if (binding) bindings.set(row.key, binding);
  }
  return Object.freeze({ ...result, bindings });
}

/**
 * Project only reviewed rows in the exact order used by the creation command. Standalone
 * indices count every participant, including manual rows before or between group entries.
 * Session callers reuse each row's stable key as their existing rowKey. Conflict decisions
 * can reference manual rows too. A null result with bindings must block submission.
 */
export function groupRosterInput(draft: GroupRosterDraft, session: boolean): GroupRosterInput | null {
  if (!draft.bindings.size) return null;
  const review = reviewRoster(groupRosterDraft(draft));
  if (!review.canApply) return null;
  const index = new Map(review.entries.map(({ row, index }) => [row.key, index]));
  const reference = (key: string) => session ? { rowKey: key } : { inputIndex: index.get(key)! };
  const bindings: GroupRosterInput['bindings'] = [];
  for (const { row } of review.entries) {
    const binding = draft.bindings.get(row.key);
    if (!binding) continue;
    const { group, memberId, memberVersion } = binding;
    bindings.push({
      ...reference(row.key), groupId: group.id, expectedVersion: group.version,
      memberId, expectedMemberVersion: memberVersion,
    });
  }
  return {
    bindings,
    resolutions: review.resolutions.map(({ code, rows }) => ({
      code, rows: rows.map(({ key, firstName, lastName, email }) => ({
        ...reference(key), firstName, lastName, email,
      })),
    })),
  };
}

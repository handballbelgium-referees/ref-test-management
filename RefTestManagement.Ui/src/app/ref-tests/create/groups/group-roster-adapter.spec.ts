import { describe, expect, it } from 'vitest';
import type { GroupItem, GroupMember } from '../../../participant-groups/participant-group-data';
import { applyRoster, reviewRoster } from '../roster/roster-draft';
import {
  canSelect, groupRosterDraft, groupRosterInput, proposedCount, proposeRoster, selectedRoster,
  type GroupBatch, type GroupRosterDraft,
} from './group-roster-adapter';

describe('group roster adapter', () => {
  const manual = { key: 'first', position: 1, firstName: 'Test A', lastName: 'Fixture', email: 'a@example.invalid' };
  const draft: GroupRosterDraft = { rows: [manual], capacity: 200, bindings: new Map() };
  const group: GroupItem = { id: 'group', name: 'Test group', version: '4', count: 1000 };

  function pick(position: number) {
    const member: GroupMember = {
      id: 'm' + position, version: '3', firstName: 'Test ' + position, lastName: 'Fixture',
      email: position + '@example.invalid', confirmedAtUtc: '2098-01-01T00:00:00Z', expiresAtUtc: '2099-01-01T00:00:00Z',
    };
    return { position, member };
  }

  const batch = { group, picks: [pick(5), pick(2)] };
  const batches = new Map([[group.id, batch]]);

  it('orders by original draft, selected groups and source position, using stable opaque keys', () => {
    const next = { ...group, id: 'next', name: 'Test group B' };
    const plan = proposeRoster(draft, new Map([...batches, [next.id, { group: next, picks: [pick(1)] }]]));
    expect(plan.rows.map(row => row.position)).toEqual([1, 2, 5, 1]);
    expect(plan.rows[0]).toBe(manual);
    expect(plan.rows[3].source).toBe(next.name);
    expect(plan.bindings.get(plan.rows[1].key)).toMatchObject({ memberId: 'm2', position: 2 });
    expect(plan.bindings.get(plan.rows[3].key)?.group.id).toBe('next');
    expect(new Set(plan.rows.map(row => row.key)).size).toBe(4);
    expect(plan.rows[1].key).not.toContain('@');
    expect(draft.rows).toHaveLength(1);
    expect(draft.bindings.size).toBe(0);
  });

  it('projects only member references and the exact reviewed fields and keys, including manual participants', () => {
    const plan = proposeRoster(draft, batches);
    const edited = { ...plan.rows[2], firstName: 'Edited', email: manual.email };
    const revised = { ...plan, rows: [manual, edited, plan.rows[1]] };
    expect(groupRosterInput(revised, false)).toBeNull();
    const resolution = reviewRoster(groupRosterDraft(revised)).entries[0].problems[0].resolution!;
    const confirmed = { ...revised, resolutions: [resolution] };
    const binding = { groupId: 'group', expectedVersion: '4', expectedMemberVersion: '3' };
    const standalone = groupRosterInput(confirmed, false)!;
    expect(standalone.bindings).toEqual([
      { ...binding, inputIndex: 1, memberId: 'm5' }, { ...binding, inputIndex: 2, memberId: 'm2' },
    ]);
    expect(standalone.resolutions).toEqual([{
      code: 'ROSTER_SHARED_MAILBOX', rows: [
        { inputIndex: 0, firstName: manual.firstName, lastName: manual.lastName, email: manual.email },
        { inputIndex: 1, firstName: edited.firstName, lastName: edited.lastName, email: manual.email },
      ],
    }]);
    const session = groupRosterInput(confirmed, true)!;
    expect(session.bindings).toEqual([
      { ...binding, rowKey: edited.key, memberId: 'm5' },
      { ...binding, rowKey: plan.rows[1].key, memberId: 'm2' },
    ]);
    expect(session.resolutions?.[0].rows.map(row => row.rowKey)).toEqual([manual.key, edited.key]);
    expect(JSON.stringify(session)).not.toContain('inputIndex');
    expect(JSON.stringify(standalone)).not.toContain('rowKey');
  });

  it('does not silently detach missing, expired, oversized or unavailable bindings', () => {
    const plan = proposeRoster(draft, batches);
    expect(groupRosterInput(draft, false)).toBeNull();
    expect(groupRosterInput({ ...plan, rows: plan.rows.slice(1, 2) }, false)).toBeNull();
    expect(groupRosterInput({ ...plan, capacity: 1 }, false)).toBeNull();
    const key = plan.rows[1].key;
    const bindings = new Map(plan.bindings);
    bindings.set(key, { ...bindings.get(key)!, expiresAtUtc: '2000-01-01T00:00:00Z' });
    expect(groupRosterInput({ ...plan, bindings }, true)).toBeNull();
    expect(groupRosterInput({ ...plan, blocked: [{ code: 'ROSTER_INVALID_BINDING', keys: [key] }] }, true))
      .toBeNull();
    const kept = applyRoster(groupRosterDraft({ ...plan, bindings }), new Set([key]))!;
    const selection = selectedRoster(plan, kept);
    expect([...selection.bindings.keys()]).toEqual([plan.rows[2].key]);
    expect(groupRosterInput({ ...selection, capacity: 2 }, false)?.bindings[0].inputIndex).toBe(1);
  });

  it('keeps repeated sources blocked across edits until one remains and rejects superseded revisions', () => {
    const former = proposeRoster(draft, batches);
    const plan = proposeRoster(former, batches);
    const rows = plan.rows.map((row, i) => ({ ...row, firstName: 'Test ' + i, email: i + '@example.invalid' }));
    const revised = groupRosterDraft({ ...plan, rows });
    expect(reviewRoster(revised).totals.unresolved).toBe(4);
    expect(applyRoster(revised)).toBeNull();
    const kept = applyRoster(revised, new Set([rows[1].key, rows[4].key]))!;
    expect([...selectedRoster(plan, kept).bindings.keys()]).toEqual([rows[2].key, rows[3].key]);
    const newer = { ...batch, group: { ...group, version: '5' } };
    const stale = proposeRoster(former, new Map([[group.id, newer]]));
    expect(reviewRoster(groupRosterDraft(stale)).totals.invalid).toBe(2);
  });

  it('bounds each incoming proposal independently and allows another operation within final capacity', () => {
    const choices = new Map<string, GroupBatch>();
    for (let i = 1; i <= 20; i++) {
      const current = { ...group, id: 'g' + i };
      expect(canSelect(choices, current, 1)).toBe(true);
      choices.set(current.id, { group: current, picks: [pick(i)] });
    }
    expect(proposedCount(choices)).toBe(20);
    expect(canSelect(choices, group, 1)).toBe(false);
    expect(canSelect(choices, choices.get('g1')!.group, 981)).toBe(true);
    expect(canSelect(choices, choices.get('g1')!.group, 982)).toBe(false);
    expect(canSelect(new Map(), group, 1000)).toBe(true);
    expect(canSelect(new Map(), { ...group, count: 1001 }, 1001)).toBe(false);
    const first = proposeRoster(draft, choices);
    const next = proposeRoster(first, new Map([[group.id, { group, picks: [pick(21)] }]]));
    expect(groupRosterInput(next, true)?.bindings).toHaveLength(21);
  });
});

import { describe, expect, it } from 'vitest';
import { applyRoster, reviewRoster, serverReview, type RosterCandidate, type RosterDraft } from './roster-draft';

function candidate(position: number): RosterCandidate {
  return {
    key: 'r' + position, position, firstName: 'Test ' + position, lastName: 'Fixture',
    email: 'test' + position + '@example.invalid',
  };
}

describe('roster draft', () => {
  const first = candidate(1);
  const second = { ...candidate(2), email: first.email };
  const shared: RosterDraft = { rows: [first, second], capacity: 200 };

  it('reconciles two originals and two ordered batches of five and four, accepting nine of eleven', () => {
    const rows = Array.from({ length: 11 }, (_, i) => candidate(i + 1));
    rows[2] = { ...first, key: 'r3', position: 1 };
    rows[7] = { ...rows[4], key: 'r8', position: 1 };
    rows[10] = { ...rows[10], email: rows[9].email };
    const draft = { rows, capacity: 200 };
    const initial = reviewRoster(draft);
    expect(initial.totals).toEqual({ accepted: 5, unresolved: 6, invalid: 0, skipped: 0 });
    expect(initial.entries[0].problems[0].resolution).toBeUndefined();
    const resolutions = [initial.entries[10].problems[0].resolution!];
    const skipped = new Set(['r3', 'r8']);
    expect(applyRoster({ ...draft, resolutions })).toBeNull();
    expect(applyRoster(draft, skipped)).toBeNull();
    expect(reviewRoster({ ...draft, resolutions }, skipped).totals)
      .toEqual({ accepted: 9, unresolved: 0, invalid: 0, skipped: 2 });
    const output = applyRoster({ ...draft, resolutions }, skipped)!;
    expect(output.rows.map(row => row.key)).toEqual(['r1', 'r2', 'r4', 'r5', 'r6', 'r7', 'r9', 'r10', 'r11']);
    expect(output.rows[0]).not.toBe(first);
    expect(Object.isFrozen(output.rows[0])).toBe(true);
    expect(Object.isFrozen(output.rows)).toBe(true);
    expect(Object.isFrozen(output.resolutions[0].rows)).toBe(true);
    expect(rows).toHaveLength(11);
  });

  it('keeps partial and touched blank rows for correction and ignores only a pristine placeholder', () => {
    const blank = { ...first, firstName: '', lastName: '', email: '', pristine: true };
    const draft = {
      capacity: 3, rows: [blank, { ...blank, key: 'p', email: first.email }, { ...blank, key: 't', pristine: false }],
    };
    expect(reviewRoster(draft).entries.map(entry => entry.row.key)).toEqual(['p', 't']);
    expect(reviewRoster(draft).totals.invalid).toBe(2);
    expect(applyRoster(draft)).toBeNull();
  });

  it('requires an exact decision for each overlapping set and invalidates value and membership changes', () => {
    const third = { ...candidate(3), firstName: first.firstName };
    const draft = { ...shared, rows: [first, second, third] };
    const review = reviewRoster(draft);
    expect(review.totals.unresolved).toBe(3);
    const resolutions = review.entries[0].problems.map(issue => issue.resolution!);
    expect(reviewRoster({ ...draft, resolutions: resolutions.slice(0, 1) }).totals.unresolved).toBe(2);
    expect(applyRoster({ ...draft, resolutions, rows: [third, first, second] })?.resolutions).toHaveLength(2);
    for (const edit of [{ key: 'new' }, { lastName: 'Corrected' }]) {
      expect(applyRoster({ ...draft, resolutions, rows: [first, { ...second, ...edit }, third] })).toBeNull();
    }
    const enlarged = [...draft.rows, { ...candidate(4), email: first.email }];
    expect(reviewRoster({ ...draft, rows: enlarged, resolutions }).totals.unresolved).toBe(3);
    const repeated = { ...resolutions[0], rows: [first, first] };
    expect(applyRoster({ ...draft, resolutions: [repeated, resolutions[1]] })).toBeNull();
    expect(applyRoster({ ...draft, resolutions }, new Set([first.key]))?.resolutions).toEqual([]);
  });

  it('blocks malformed references and repeated sources through contact corrections', () => {
    for (const edit of [{ key: '' }, { key: first.key }, { position: 0 }, { position: 1.5 }]) {
      expect(reviewRoster({ ...shared, rows: [first, { ...second, ...edit }] }).blocked).toBe(true);
    }
    const rows = [first, candidate(2)];
    const blocked = [{ code: 'ROSTER_REPEATED_SOURCE' as const, keys: ['r1', 'r2'] }];
    expect(applyRoster({ ...shared, rows, blocked })).toBeNull();
    expect(applyRoster({ ...shared, rows, blocked }, new Set(['r2']))?.rows).toHaveLength(1);
    const server = serverReview(rows, [{ code: 'ROSTER_INVALID_BINDING', keys: ['r2'] }]);
    expect(reviewRoster({ ...shared, rows: [first, { ...rows[1], lastName: 'Correction' }], server })
      .totals.invalid).toBe(1);
    expect(applyRoster({ ...shared, rows, server }, new Set(['r2']))?.server).toBeUndefined();
  });

  it('never truncates the roster or considers an oversized proposal accepted', () => {
    for (const size of [0, 1, 199, 200, 201, 1000]) {
      const rows = Array.from({ length: size }, (_, i) => candidate(i + 1));
      const draft = { rows, capacity: 200 };
      const review = reviewRoster(draft);
      expect(review.entries).toHaveLength(size);
      expect(review.canApply).toBe(size >= 1 && size <= 200);
      expect(reviewRoster({ ...draft, capacity: 1 }).canApply).toBe(size === 1);
      expect(reviewRoster({ ...draft, capacity: 201 }).canApply).toBe(false);
      if (size > 200) {
        expect(applyRoster(draft)).toBeNull();
        expect(applyRoster(draft, new Set(rows.slice(200).map(row => row.key)))?.rows).toHaveLength(200);
      }
    }
  });

  it('reopens prior acknowledgements on a refusal and adopts the server classification for unchanged rows', () => {
    const resolutions = [reviewRoster(shared).entries[0].problems[0].resolution!];
    const server = serverReview(shared.rows, [{ code: 'ROSTER_SHARED_MAILBOX', keys: ['r2', 'r1'] }]);
    const refused = { ...shared, server, resolutions };
    expect(applyRoster(refused)).toBeNull();
    const confirmed = reviewRoster(refused).entries[0].problems[0].resolution!;
    expect(applyRoster({ ...refused, resolutions: [confirmed] })?.resolutions).toHaveLength(1);
    const duplicate = serverReview(shared.rows, [{ code: 'ROSTER_DUPLICATE', keys: ['r1', 'r2'] }]);
    const issue = reviewRoster({ ...refused, server: duplicate }).entries[0].problems;
    expect(issue.map(p => p.code)).toEqual(['ROSTER_DUPLICATE']);
    const noConflict = serverReview(shared.rows, [{ code: 'ROSTER_INVALID_RESOLUTION', keys: [] }]);
    expect(applyRoster({ ...refused, server: noConflict })?.resolutions).toEqual([]);
  });

  it('keeps server-only Unicode conflicts across unrelated skips without retaining skipped contacts', () => {
    const rows = [{ ...first, firstName: 'Testß' }, { ...candidate(2), firstName: 'TestSS' }, candidate(3)];
    expect(reviewRoster({ ...shared, rows }).canApply).toBe(true);
    const server = serverReview(rows, [{ code: 'ROSTER_NAMESAKE', keys: ['r1', 'r2'] }]);
    const draft = { ...shared, rows, server };
    const pending = reviewRoster(draft);
    expect(pending.totals.unresolved).toBe(2);
    const resolutions = [pending.entries[1].problems[0].resolution!];
    const result = applyRoster({ ...draft, resolutions }, new Set(['r3']))!;
    expect(result.server?.rows.map(row => row.key)).toEqual(['r1', 'r2']);
    expect(reviewRoster({ ...result, capacity: 200 }).resolutions).toEqual(resolutions);
    const revised = { ...draft, rows: [first, rows[1], rows[2]], resolutions };
    expect(applyRoster(revised)?.resolutions).toEqual([]);
    expect(applyRoster(revised)?.server).toBeUndefined();
  });
});

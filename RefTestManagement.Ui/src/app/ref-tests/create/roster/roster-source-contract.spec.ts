import { describe, expect, it } from 'vitest';
import { applyRoster, reviewRoster, type RosterCandidate, type RosterDraft } from './roster-draft';
import type { RosterContact } from './roster-validation';

describe('roster source contract', () => {
  // A file-like adapter carries spreadsheet positions through gaps. No parser, application
  // injector, group access or persistence is needed to reconcile these contacts.
  const source = (position: number, row: RosterContact): RosterCandidate =>
    ({ ...row, position, source: 'Sheet A', key: 'sheet-' + position });
  const contact = (index: number): RosterContact =>
    ({ firstName: 'Fixture ' + index, lastName: 'Équipe', email: 'row-' + index + '@example.invalid' });
  const manual = [1, 2].map(position => ({ ...contact(position), position, key: 'manual-' + position }));

  it('reconciles eleven candidates into nine detached contacts and keeps their original positions', () => {
    const incoming = [
      source(2, { ...contact(1), lastName: 'E\u0301quipe' }),
      source(5, contact(3)), source(7, contact(4)), source(8, contact(5)), source(9, contact(6)),
      source(11, contact(3)), source(14, contact(7)), source(19, contact(8)),
      source(31, { ...contact(9), email: contact(8).email.toUpperCase() }),
    ];
    const draft: RosterDraft = { rows: [...manual, ...incoming], capacity: 200 };
    const before = structuredClone(draft);
    expect(reviewRoster(draft).entries).toHaveLength(11);
    expect(applyRoster(draft)).toBeNull();

    const skipped = new Set(['sheet-2', 'sheet-11']);
    const review = reviewRoster(draft, skipped);
    expect(review.totals).toEqual({ accepted: 7, skipped: 2, unresolved: 2, invalid: 0 });
    const resolution = review.entries.at(-1)?.problems[0].resolution;
    expect(resolution?.code).toBe('ROSTER_SHARED_MAILBOX');
    const resolved = { ...draft, resolutions: [resolution!] };
    const applied = applyRoster(resolved, skipped);
    expect(applied?.rows.map(r => r.position)).toEqual([1, 2, 5, 7, 8, 9, 14, 19, 31]);
    expect(applied?.rows.at(-1)?.key).toBe('sheet-31');
    expect(applied?.rows[2]).not.toBe(incoming[1]);
    expect(Object.isFrozen(applied?.rows)).toBe(true);
    expect(draft).toEqual(before);
    expect(applyRoster({ ...resolved, capacity: 1 }, skipped)).toBeNull();
    expect(applyRoster({ ...resolved, rows: resolved.rows.map(row =>
      row.position === 31 ? { ...row, firstName: 'Changed' } : row) }, skipped)).toBeNull();
  });

  it('keeps partially typed rows for correction and ignores only the pristine blank placeholder', () => {
    const blank = { firstName: '', lastName: '', email: '', position: 1, key: 'empty', pristine: true };
    const partial = { ...blank, key: 'manual', firstName: 'Fixture' };
    const incoming = source(47, contact(5));
    const draft = { rows: [blank, partial, incoming], capacity: 1 };
    const review = reviewRoster(draft);
    expect(review.entries.map(item => item.row.key)).toEqual(['manual', 'sheet-47']);
    expect(review.totals.invalid).toBe(1);
    expect(applyRoster(draft)).toBeNull();
    expect(applyRoster(draft, new Set(['manual']))?.rows).toEqual([incoming]);
  });
});

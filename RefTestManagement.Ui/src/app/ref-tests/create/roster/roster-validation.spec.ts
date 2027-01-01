import { describe, expect, it } from 'vitest';
import {
  duplicateMailboxes, rosterProblems, validContactField, validParticipant, validSessionText,
} from './roster-validation';

describe('roster validation', () => {
  // Synthetic cases mirror RosterValidationTests. Positions become stable local keys in the UI.
  const first = { key: 'a', firstName: 'Tést One', lastName: "O'Fixture de Test", email: 'shared@example.invalid' };
  const second = { ...first, key: 'b', firstName: 'Test Two' };
  const third = { ...first, key: 'c', email: 'other@example.invalid' };

  it('uses NFC, invariant case and folded name whitespace without modifying the input', () => {
    const repeat = Object.freeze({
      key: 'd', firstName: '  TE\u0301ST   ONE ', lastName: " o'fixture  DE Test  ", email: ' SHARED@EXAMPLE.INVALID ',
    });
    expect(rosterProblems([first, second, repeat])).toEqual([
      { code: 'ROSTER_DUPLICATE', keys: ['a', 'd'] },
      { code: 'ROSTER_SHARED_MAILBOX', keys: ['a', 'b', 'd'] },
    ]);
  });

  it('distinguishes overlapping mailbox and name sets using only codes and keys', () => {
    expect(rosterProblems([first, second, third, { ...second, key: 'd', firstName: 'Test Three' }])).toEqual([
      { code: 'ROSTER_SHARED_MAILBOX', keys: ['a', 'b', 'd'] },
      { code: 'ROSTER_NAMESAKE', keys: ['a', 'c'] },
    ]);
  });

  it('preserves accents, punctuation, aliases and sharp s versus double S', () => {
    for (const edit of [{ firstName: 'Test One' }, { lastName: 'OFixture de Test' }]) {
      expect(rosterProblems([first, { ...second, ...edit }])[0].code).toBe('ROSTER_SHARED_MAILBOX');
    }
    for (const email of ['s.hared@example.invalid', 'shared+tag@example.invalid']) {
      expect(rosterProblems([first, { ...third, email }])[0].code).toBe('ROSTER_NAMESAKE');
    }
    expect(rosterProblems([
      { ...first, firstName: 'Testß', email: 'ß@example.invalid' },
      { ...second, firstName: 'TestSS', email: 'ss@example.invalid' },
    ])).toEqual([]);
  });

  it('checks individual fields and excludes malformed rows from other conflicts', () => {
    for (const value of ['', ' ', 'x'.repeat(257), 'invalid\ntext', 'x\u0080']) {
      expect(validSessionText(value)).toBe(false);
      expect(validParticipant({ ...first, lastName: value })).toBe(false);
    }
    expect(validSessionText(' ' + 'x'.repeat(256) + ' ')).toBe(true);
    for (const value of ['a', '@b', 'a@', 'a@@b', 'a b@c', 'a@b c', 'a@b\n']) {
      expect(validContactField('email', value)).toBe(false);
    }
    expect(validContactField('email', '  a@b  ')).toBe(true);
    expect(rosterProblems([first, { ...second, firstName: ' ' }, { ...third, email: 'bad' }])).toEqual([
      { code: 'ROSTER_INVALID_CONTACT', keys: ['b'] },
      { code: 'ROSTER_INVALID_CONTACT', keys: ['c'] },
    ]);
  });

  it('retains the lowercase duplicate-mailbox lookup for manual sessions', () => {
    expect(duplicateMailboxes([first, { email: ' SHARED@EXAMPLE.INVALID ' }, { email: '' }, { email: ' ' }]))
      .toEqual(new Set(['shared@example.invalid']));
  });
});

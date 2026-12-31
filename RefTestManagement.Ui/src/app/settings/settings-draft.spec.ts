import { describe, expect, it } from 'vitest';
import { amend, draftIssues, matches } from './settings-draft';
import type { SettingEntry } from './settings-catalog';

const value = { number: null, flag: true, mode: null, languages: null };
const entry: SettingEntry = {
  feature: null,
  key: 'Demo:Enabled', id: 'NEGATIVE_SCORE', group: 'Demo', kind: 'BOOLEAN', access: 'LIVE',
  consumer: 'API', minimum: null, maximum: null, unit: null, impact: 'NEW_EXAMS',
  source: 'ENVIRONMENT', inheritedSource: 'ENVIRONMENT', hasOverride: false, effective: value, inherited: value,
};

describe('Settings draft', () => {
  it('requires an attachment for new reports and includes resets in that check', () => {
    const off = { ...value, flag: false };
    const fields: SettingEntry[] = [
      { ...entry, id: 'FEATURE_REQUEST_REPORTS' },
      { ...entry, id: 'FEATURE_REPORT_PDF', inherited: off, hasOverride: true },
      { ...entry, id: 'FEATURE_REPORT_EXCEL', effective: off },
      { ...entry, id: 'FEATURE_DISPATCH_REPORTS', effective: off },
    ];
    const reset = amend(new Map(), fields[1], { id: 'FEATURE_REPORT_PDF', operation: 'RESET' });
    expect(draftIssues(fields, reset, 'en').get('FEATURE_REQUEST_REPORTS')).toBe('settingsFeatures.reportFormatRequired');
    const excel = amend(reset, fields[2], { id: 'FEATURE_REPORT_EXCEL', operation: 'SET', flag: true });
    expect(draftIssues(fields, excel, 'en').size).toBe(0);
    const disabled = amend(reset, fields[0], { id: 'FEATURE_REQUEST_REPORTS', operation: 'SET', flag: false });
    expect(draftIssues(fields, disabled, 'en').size).toBe(0);
  });

  it('pins equal inherited values and drops identical saved values', () => {
    const saved = { ...entry, hasOverride: true };
    const draft = amend(new Map(), entry, { id: 'NEGATIVE_SCORE', operation: 'SET', flag: true });
    expect(draft.size).toBe(1);
    expect(matches(saved, draft.get('NEGATIVE_SCORE')!)).toBe(true);
    expect(amend(draft, saved, draft.get('NEGATIVE_SCORE')!).size).toBe(0);
    expect(amend(draft, entry, null).size).toBe(0);
    expect(amend(draft, saved, { id: 'NEGATIVE_SCORE', operation: 'RESET' }).size).toBe(1);
  });

  it('does not reapply a change to a newly locked field', () => {
    const locked = { ...entry, source: 'LOCKED' as const };
    const draft = amend(new Map(), entry, { id: 'NEGATIVE_SCORE', operation: 'SET', flag: false });
    expect(draftIssues([locked], draft, 'en').get('NEGATIVE_SCORE')).toBe('settingsEdit.locked');
    expect(amend(new Map(), locked, draft.get('NEGATIVE_SCORE')!).size).toBe(0);
  });

  it('restores a valid deployment value even when new overrides are more constrained', () => {
    const field: SettingEntry = { ...entry, id: 'BATCH_SIZE', kind: 'NUMBER', access: 'RESTART',
      hasOverride: true, minimum: 1, maximum: 100, inherited: { ...value, number: 150 } };
    expect(draftIssues([field], amend(new Map(), field, { id: 'BATCH_SIZE', operation: 'RESET' }), 'en').size).toBe(0);
    expect(draftIssues([field], amend(new Map(), field, { id: 'BATCH_SIZE', operation: 'SET', number: 150 }), 'en').size).toBe(1);
  });

  it('checks a restored review and an edited score together', () => {
    const fields: SettingEntry[] = [
      { ...entry, id: 'STANDALONE_SCORE', kind: 'PUBLICATION', effective: { ...value, mode: 'MANUAL' } },
      { ...entry, id: 'STANDALONE_REVIEW', kind: 'PUBLICATION', hasOverride: true,
        effective: { ...value, mode: 'MANUAL' }, inherited: { ...value, mode: 'IMMEDIATE' } },
    ];
    const reset = amend(new Map(), fields[1], { id: 'STANDALONE_REVIEW', operation: 'RESET' });
    expect(draftIssues(fields, reset, 'en').size).toBe(2);
    const valid = amend(reset, fields[0], { id: 'STANDALONE_SCORE', operation: 'SET', mode: 'IMMEDIATE' });
    expect(draftIssues(fields, valid, 'en').size).toBe(0);
  });
});

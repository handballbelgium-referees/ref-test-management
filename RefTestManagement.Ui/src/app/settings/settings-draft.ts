import type { ApplicationSettingChangeInput, SettingId } from '../../../graphql/generated';
import { scoringErrors } from '../ref-tests/create/scoring-draft';
import type { SettingEntry } from './settings-catalog';

export type Draft = ReadonlyMap<SettingId, ApplicationSettingChangeInput>;

/** Compare ownership as well as value. Saving the inherited value explicitly pins it. */
export function matches(entry: SettingEntry, action: ApplicationSettingChangeInput): boolean {
  if (entry.id !== action.id || entry.source === 'LOCKED') return false;
  if (action.operation === 'RESET') return !entry.hasOverride;
  if (!entry.hasOverride || !entry.effective) return false;
  const { number, flag, mode, languages } = entry.effective;
  return (action.number ?? null) === number && (action.flag ?? null) === flag &&
    (action.mode ?? null) === mode && JSON.stringify(action.languages ?? null) === JSON.stringify(languages);
}

export function amend(draft: Draft, entry: SettingEntry, action: ApplicationSettingChangeInput | null): Draft {
  if (!entry.id || entry.source === 'LOCKED' || (action && action.id !== entry.id)) return draft;
  const next = new Map(draft);
  if (!action || matches(entry, action)) next.delete(entry.id);
  else next.set(entry.id, action);
  return next;
}

/** Validate the projected batch, including values inherited by a reset in this same draft. */
export function draftIssues(entries: SettingEntry[], changes: Draft, requiredLanguage: string) {
  const issues = new Map<SettingId, string>();
  const byId = new Map(entries.filter(e => e.id).map(e => [e.id!, e]));
  function value(id: SettingId) {
    const row = byId.get(id);
    const change = changes.get(id);
    if (!change) return row?.effective;
    return change.operation === 'RESET' ? row?.inherited : change;
  }
  for (const [id] of changes) {
    const entry = byId.get(id);
    const v = value(id);
    if (!entry || entry.source === 'LOCKED' || !v) {
      issues.set(id, 'settingsEdit.locked');
      continue;
    }
    if (changes.get(id)?.operation === 'SET' && entry.kind === 'NUMBER' && (v.number == null || !Number.isInteger(v.number)
      || v.number < (entry.minimum ?? 0) || v.number > (entry.maximum ?? Number.MAX_SAFE_INTEGER))) {
      issues.set(id, 'settingsEdit.range');
    }
    if (entry.kind === 'LANGUAGES' && (!v.languages?.includes(requiredLanguage)
      || new Set(v.languages).size !== v.languages.length)) {
      issues.set(id, 'settingsEdit.languages');
    }
  }

  const inCorrect = value('IN_CORRECT')?.number;
  const notAnswered = value('NOT_ANSWERED')?.number;
  if (inCorrect != null && notAnswered != null) {
    const errors = scoringErrors({
      inCorrect, notAnswered, negativeScore: !!value('NEGATIVE_SCORE')?.flag,
      passingPercentage: value('PASSING_PERCENTAGE')?.number ?? 0,
      penalizeGuessingStrategy: !!value('PENALIZE_GUESSING_STRATEGY')?.flag,
    });
    if (errors.guessing) {
      issues.set('IN_CORRECT', 'settingsEdit.guessing');
      issues.set('PENALIZE_GUESSING_STRATEGY', 'settingsEdit.guessing');
    }
    if (errors.negative) {
      issues.set('NEGATIVE_SCORE', 'settingsEdit.negative');
      issues.set('NOT_ANSWERED', 'settingsEdit.negative');
    }
  }
  if (value('STANDALONE_REVIEW')?.mode === 'IMMEDIATE' && value('STANDALONE_SCORE')?.mode !== 'IMMEDIATE') {
    issues.set('STANDALONE_SCORE', 'settingsEdit.publication');
    issues.set('STANDALONE_REVIEW', 'settingsEdit.publication');
  }
  // Dispatch may be paused, but accepting reports still needs a configured attachment.
  if (value('FEATURE_REQUEST_REPORTS')?.flag && !value('FEATURE_REPORT_PDF')?.flag && !value('FEATURE_REPORT_EXCEL')?.flag) {
    for (const id of ['FEATURE_REQUEST_REPORTS', 'FEATURE_REPORT_PDF', 'FEATURE_REPORT_EXCEL'] as const) {
      issues.set(id, 'settingsFeatures.reportFormatRequired');
    }
  }
  return issues;
}

import type { ExpectedScoringDefaultsInput, RefTestScoringInput } from '../../../../graphql/generated';

export interface ScoringDraft {
  defaults: ExpectedScoringDefaultsInput;
  override: RefTestScoringInput | null;
}

// Only these five fields are editable. Never forward __typename or the server-owned reward.
export function editableScoring(rules: RefTestScoringInput): RefTestScoringInput {
  const { passingPercentage, inCorrect, notAnswered, negativeScore, penalizeGuessingStrategy } = rules;
  return { passingPercentage, inCorrect, notAnswered, negativeScore, penalizeGuessingStrategy };
}

function copyDefaults(defaults: ExpectedScoringDefaultsInput): ExpectedScoringDefaultsInput {
  return { ...editableScoring(defaults), correct: defaults.correct };
}

export function newScoringDraft(
  defaults: ExpectedScoringDefaultsInput,
  override: RefTestScoringInput | null = null,
): ScoringDraft {
  return { defaults: copyDefaults(defaults), override: override && editableScoring(override) };
}

export function scoringErrors(rules: RefTestScoringInput) {
  const { passingPercentage, inCorrect, notAnswered, negativeScore, penalizeGuessingStrategy } = rules;
  return {
    threshold: !Number.isInteger(passingPercentage) || passingPercentage < 0 || passingPercentage > 100,
    inCorrect: inCorrect !== -1 && inCorrect !== 0,
    notAnswered: notAnswered !== -1 && notAnswered !== 0,
    guessing: inCorrect === 0 && !penalizeGuessingStrategy,
    negative: negativeScore && inCorrect === 0 && notAnswered === 0,
  };
}

function validRules(rules: RefTestScoringInput): boolean {
  return typeof rules.negativeScore === 'boolean' &&
    typeof rules.penalizeGuessingStrategy === 'boolean' &&
    !Object.values(scoringErrors(rules)).some(Boolean);
}

export function validScoringDefaults(
  value: ExpectedScoringDefaultsInput | null | undefined,
): value is ExpectedScoringDefaultsInput {
  return value?.correct === 1 && validRules(value);
}

export function validScoring(draft: ScoringDraft | null): boolean {
  return !!draft && validScoringDefaults(draft.defaults) &&
    (draft.override === null || validRules(draft.override));
}

/** Snapshot both choices so subsequent edits cannot alter a session request awaiting replay. */
export function scoringInput(draft: ScoringDraft): {
  expectedScoringDefaults: ExpectedScoringDefaultsInput;
  scoringOverride?: RefTestScoringInput;
} {
  return {
    expectedScoringDefaults: copyDefaults(draft.defaults),
    ...(draft.override ? { scoringOverride: editableScoring(draft.override) } : {}),
  };
}

import { describe, expect, it } from 'vitest';
import {
  editableScoring, newScoringDraft, scoringInput, validScoring, validScoringDefaults,
} from './scoring-draft';

const defaults = {
  correct: 1, inCorrect: -1, notAnswered: 0, passingPercentage: 80,
  negativeScore: false, penalizeGuessingStrategy: false,
};

describe('scoring drafts', () => {
  it('echoes just the six reviewed values even when using defaults', () => {
    const source = { ...defaults, __typename: 'ScoreConfiguration' };
    const draft = newScoringDraft(source);
    source.passingPercentage = 50;
    expect(draft).toEqual({ defaults, override: null });
    expect(scoringInput(draft)).toStrictEqual({ expectedScoringDefaults: defaults });
  });

  it('snapshots only editable settings on an intentional override, including zero and false', () => {
    const draft = newScoringDraft(defaults);
    draft.override = { ...editableScoring(defaults), passingPercentage: 0 };
    const request = scoringInput(draft);
    draft.override.passingPercentage = 90;
    draft.defaults.notAnswered = -1;
    expect(request).toStrictEqual({
      expectedScoringDefaults: defaults,
      scoringOverride: {
        passingPercentage: 0, inCorrect: -1, notAnswered: 0,
        negativeScore: false, penalizeGuessingStrategy: false,
      },
    });
  });

  it('retains the override even when staff choose the same values as the defaults', () => {
    const draft = newScoringDraft(defaults);
    draft.override = editableScoring(defaults);
    expect(scoringInput(draft).scoringOverride).toStrictEqual(draft.override);
  });

  it('detaches an imported override and discards both metadata and the reward', () => {
    const source = { ...defaults, correct: 42, __typename: 'ScoringRules', passingPercentage: 0 };
    const draft = newScoringDraft(defaults, source);
    source.passingPercentage = 90;
    expect(draft.override).toStrictEqual({ ...editableScoring(defaults), passingPercentage: 0 });
    expect(validScoring(draft)).toBe(true);
  });

  it('checks both the defaults and custom settings before review', () => {
    expect(validScoring(null)).toBe(false);
    expect(validScoringDefaults(undefined)).toBe(false);
    const draft = newScoringDraft(defaults);
    draft.override = editableScoring(defaults);
    draft.defaults.correct = 2;
    expect(validScoring(draft)).toBe(false);
    draft.defaults.correct = 1;
    draft.override.notAnswered = -2;
    expect(validScoring(draft)).toBe(false);
  });

  it.each([NaN, Infinity, -1, 0.1, 99.5, 101])('rejects a pass mark of %s', passingPercentage => {
    expect(validScoringDefaults({ ...defaults, passingPercentage })).toBe(false);
  });

  it('rejects malformed or partial defaults', () => {
    expect(validScoringDefaults({ ...defaults, correct: 0 })).toBe(false);
    expect(validScoringDefaults({ ...defaults, inCorrect: 1 })).toBe(false);
    expect(validScoringDefaults({ ...defaults, notAnswered: -0.5 })).toBe(false);
    expect(validScoringDefaults({ ...defaults, negativeScore: undefined } as unknown as typeof defaults)).toBe(false);
  });

  it('covers both boundaries and all combinations of penalties, negative points and select-all', () => {
    for (const passingPercentage of [0, 100]) {
      for (const inCorrect of [0, -1]) {
        for (const notAnswered of [0, -1]) {
          for (const negativeScore of [false, true]) {
            for (const penalizeGuessingStrategy of [false, true]) {
              const settings = { passingPercentage, inCorrect, notAnswered, negativeScore, penalizeGuessingStrategy };
              const valid = inCorrect === -1 ||
                (penalizeGuessingStrategy && (notAnswered === -1 || !negativeScore));
              expect(validScoringDefaults({ ...settings, correct: 1 })).toBe(valid);
              expect(validScoring({ defaults, override: settings })).toBe(valid);
            }
          }
        }
      }
    }
  });
});

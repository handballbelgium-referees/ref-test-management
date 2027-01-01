import { describe, expect, it } from 'vitest';
import type {
  GetExamCreationDefaultsQuery, PreviewRefTestTemplateQuery, RefTestTemplateConfigurationInput,
} from '../../../../graphql/generated';
import {
  ConfigurationAccess, ConfigurationSource, extractExamConfiguration, projectExamConfiguration,
} from './exam-configuration-draft';
import { newPublicationDraft } from './publication-draft';
import { newScoringDraft } from './scoring-draft';

const defaults: GetExamCreationDefaultsQuery['examCreationDefaults'] = {
  marker: 'fresh',
  validitySeconds: 93_784,
  scoring: {
    correct: 1, inCorrect: -1, notAnswered: 0, passingPercentage: 80,
    negativeScore: false, penalizeGuessingStrategy: false,
  },
  publication: {
    revision: 1, score: 'IMMEDIATE', review: 'MANUAL',
    scoreModes: ['IMMEDIATE', 'MANUAL'], reviewModes: ['IMMEDIATE', 'MANUAL'],
  },
};

const access: ConfigurationAccess = {
  fixed: true, individual: true, customWindows: true, invitations: true,
  results: true, scoring: true, publication: true,
};

function preview(): PreviewRefTestTemplateQuery['previewRefTestTemplate'] {
  return {
    id: 'library-id', name: 'Library entry', version: '4', defaults,
    numberOfQuestions: 2, selection: 'FIXED', specificQuestionNumbers: ['01-B', '02.A'],
    maxTimeInMinutes: 45, invitationMode: 'SCHEDULED', sendAutomatedResults: true,
    inheritScoring: false,
    scoringOverride: {
      inCorrect: -1, notAnswered: 0, passingPercentage: 0, negativeScore: false, penalizeGuessingStrategy: false,
    },
    inheritPublication: false, publicationOverride: { score: 'IMMEDIATE', review: 'MANUAL' },
    problems: [],
  };
}

describe('Reusable exam configuration', () => {
  it('round trips the reusable subset without retaining source values or requiring sitting dates', () => {
    const source = preview();
    const draft = projectExamConfiguration(source, source.defaults, false, access)!;
    source.specificQuestionNumbers!.reverse();
    source.scoringOverride!.passingPercentage = 90;
    source.publicationOverride!.score = 'MANUAL';
    const input: RefTestTemplateConfigurationInput | null = extractExamConfiguration(draft, access);
    draft.specificQuestionNumbers.length = 0;
    draft.scoring!.override!.passingPercentage = 45;
    draft.publication!.override!.review = 'IMMEDIATE';
    expect(input).toStrictEqual({
      numberOfQuestions: 2, selection: 'FIXED', specificQuestionNumbers: ['01-B', '02.A'],
      maxTimeInMinutes: 45, invitationMode: 'SCHEDULED', sendAutomatedResults: true,
      scoringOverride: {
        inCorrect: -1, notAnswered: 0, passingPercentage: 0, negativeScore: false, penalizeGuessingStrategy: false,
      },
      publicationOverride: { score: 'IMMEDIATE', review: 'MANUAL' },
    });
  });

  it.each(['SHARED_RANDOM', 'RANDOM_PER_PARTICIPANT'] as const)(
    'copies an ordinary %s source without library access or any prior sitting state', selection => {
      const ordinary = {
        selection, numberOfQuestions: 22, specificQuestionNumbers: null, maxTimeInMinutes: 35,
        invitationMode: 'AT_OPENING' as const, sendAutomatedResults: false,
        inheritScoring: true, scoringOverride: null, inheritPublication: true, publicationOverride: null,
        problems: [], title: 'Old', rows: [{}], requestId: 'old', opensAt: '2021-01-01', invitationAt: 'old',
        schedule: { startBefore: 'old', validity: 'PT5S' }, marker: 'stale', questionIds: ['old'],
      };
      const limited = { ...access, templates: false, fixed: false, scoring: false, publication: false };
      const draft = projectExamConfiguration(ordinary, defaults, false, limited)!;
      expect(draft).toStrictEqual({
        marker: 'fresh', selection, numberOfQuestions: 22, specificQuestionNumbers: [], maxTimeInMinutes: 35,
        schedule: {
          mode: 'AT_OPENING', immediate: false, fixed: false, requireTimedOpening: true,
          opensAt: '', opensAtOffset: '', startBefore: '', startBeforeOffset: '', invitationAt: '', invitationAtOffset: '',
          days: 1, hours: 2, minutes: 3, seconds: 4, defaultValiditySeconds: 93_784,
        },
        sendAutomatedResults: false, scoring: newScoringDraft(defaults.scoring),
        publication: newPublicationDraft(defaults.publication, false), problems: [],
      });
      expect(extractExamConfiguration(draft, limited)).toStrictEqual({
        selection, numberOfQuestions: 22, maxTimeInMinutes: 35, invitationMode: 'AT_OPENING', sendAutomatedResults: false,
      });
    });

  it('keeps missing numbers ordered and unresolved until an explicit correction', () => {
    const source = preview();
    source.problems = [{ field: 'questions', code: 'REFTEST_QUESTIONS_MISSING', position: 1 }];
    const draft = projectExamConfiguration(source, defaults, false, access)!;
    expect(draft.selection).toBe('FIXED');
    expect(draft.specificQuestionNumbers).toEqual(['01-B', '02.A']);
    expect(draft.problems).toStrictEqual(source.problems);
    expect(extractExamConfiguration(draft, access)).toBeNull();
    draft.specificQuestionNumbers[1] = '03-C';
    draft.problems = [];
    expect(extractExamConfiguration(draft, access)?.specificQuestionNumbers).toEqual(['01-B', '03-C']);
    source.problems[0].position = 2;
    expect(projectExamConfiguration(source, defaults, false, access)).toBeNull();
    source.problems = [{ field: 'questions', code: 'REFTEST_QUESTIONS_UNAVAILABLE', position: null }];
    expect(projectExamConfiguration(source, defaults, false, access)).toBeNull();
  });

  it('redacts choices and missing positions after a local loss of access without using defaults', () => {
    const source = preview();
    source.problems = [{ field: 'questions', code: 'REFTEST_QUESTIONS_MISSING', position: 1 }];
    const denied = {
      ...access, fixed: false, customWindows: false, scoring: false, publication: false, results: false,
    };
    const draft = projectExamConfiguration(source, defaults, false, denied)!;
    expect(draft).toMatchObject({
      selection: null, specificQuestionNumbers: [], schedule: null, scoring: null,
      publication: null, sendAutomatedResults: null,
    });
    expect(draft.problems.map(problem => problem.field).sort())
      .toEqual(['invitations', 'publication', 'questions', 'results', 'scoring']);
    expect(draft.problems.every(problem => problem.position == null && problem.code === 'FEATURE_DISABLED')).toBe(true);
    expect(extractExamConfiguration(draft, access)).toBeNull();
    expect(extractExamConfiguration({ ...draft, problems: [] }, access)).toBeNull();
  });

  it('never treats a protected override as inherited', () => {
    const source = preview();
    source.scoringOverride = null;
    source.problems = [{ field: 'scoring', code: 'TEMPLATE_FORBIDDEN', position: null }];
    const draft = projectExamConfiguration(source, defaults, false, access)!;
    expect(draft.scoring).toBeNull();
    expect(draft.problems).toStrictEqual(source.problems);
    expect(draft.publication?.override).toStrictEqual(source.publicationOverride);
    expect(extractExamConfiguration(draft, access)).toBeNull();
  });

  it('retains a visible incompatible policy until staff correct it for the destination', () => {
    const source = preview();
    source.publicationOverride!.review = 'SESSION_CLOSE';
    const draft = projectExamConfiguration(source, defaults, false, access)!;
    expect(draft.publication?.override?.review).toBe('SESSION_CLOSE');
    expect(draft.problems).toMatchObject([{ field: 'publication', code: 'REFTEST_PUBLICATION_INVALID' }]);
    draft.problems = [];
    expect(extractExamConfiguration(draft, access)).toBeNull();
    draft.publication!.override = null;
    expect(extractExamConfiguration(draft, access)?.publicationOverride).toBeUndefined();
  });

  it('rechecks all choices at extraction, including permissions changed since review', () => {
    const draft = projectExamConfiguration(preview(), defaults, false, access)!;
    for (const key of ['fixed', 'scoring', 'publication', 'invitations', 'customWindows', 'results']) {
      expect(extractExamConfiguration(draft, { ...access, [key]: false })).toBeNull();
    }
    draft.selection = 'RANDOM_PER_PARTICIPANT';
    expect(extractExamConfiguration(draft, access)).toBeNull();
    draft.specificQuestionNumbers = [];
    expect(extractExamConfiguration(draft, { ...access, individual: false })).toBeNull();
    draft.scoring!.override!.passingPercentage = 101;
    expect(extractExamConfiguration(draft, access)).toBeNull();
  });

  it('rejects invalid counts, malformed numbers and stale or missing defaults', () => {
    const source: ConfigurationSource = preview();
    for (const numbers of [[], ['A'], ['A', ' A '], ['A', ' '], ['A', 'A,B'], ['A', '\ud800'],
      ['A', 'x'.repeat(257)], ['A', 'B\n']]) {
      expect(projectExamConfiguration({ ...source, specificQuestionNumbers: numbers }, defaults, false, access)).toBeNull();
    }
    for (const patch of [{ numberOfQuestions: 201 }, { maxTimeInMinutes: 0 }, { maxTimeInMinutes: 2 ** 31 }]) {
      expect(projectExamConfiguration({ ...source, ...patch }, defaults, false, access)).toBeNull();
    }
    for (const patch of [{ marker: '' }, { validitySeconds: 0 }, { scoring: { ...defaults.scoring, correct: 2 } }]) {
      expect(projectExamConfiguration(source, { ...defaults, ...patch }, false, access)).toBeNull();
    }
  });
});

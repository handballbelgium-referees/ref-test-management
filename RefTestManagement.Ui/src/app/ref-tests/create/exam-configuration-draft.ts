import type {
  ExamQuestionSelection, GetExamCreationDefaultsQuery, InvitationMode, RefTestPublicationInput, RefTestScoringInput,
} from '../../../../graphql/generated';
import { freshScheduleDraft, isTimedInvitation, ScheduleDraft } from '../../shared/components/exam-schedule/schedule-time';
import { allowedPublication, newPublicationDraft, PublicationDraft, publicationInput } from './publication-draft';
import { newScoringDraft, ScoringDraft, scoringInput, validScoring, validScoringDefaults } from './scoring-draft';

type CreationDefaults = GetExamCreationDefaultsQuery['examCreationDefaults'];

/** Reusable choices only. A missing override means to inherit at the destination. */
export interface ExamConfiguration {
  selection: ExamQuestionSelection;
  numberOfQuestions: number;
  specificQuestionNumbers?: string[];
  maxTimeInMinutes: number;
  invitationMode: InvitationMode;
  sendAutomatedResults: boolean;
  scoringOverride?: RefTestScoringInput;
  publicationOverride?: RefTestPublicationInput;
}

export interface ConfigurationProblem {
  field: string;
  code: string;
  position?: number | null;
}

/** A source can be authorized to disclose just part of its configuration. */
export interface ConfigurationSource {
  selection: ExamQuestionSelection | null;
  numberOfQuestions: number;
  specificQuestionNumbers: readonly string[] | null;
  maxTimeInMinutes: number;
  invitationMode: InvitationMode | null;
  sendAutomatedResults: boolean | null;
  inheritScoring: boolean;
  scoringOverride: RefTestScoringInput | null;
  inheritPublication: boolean;
  publicationOverride: RefTestPublicationInput | null;
  problems: readonly ConfigurationProblem[];
}

export interface ConfigurationAccess {
  fixed: boolean;
  individual: boolean;
  customWindows: boolean;
  invitations: boolean;
  results: boolean;
  scoring: boolean;
  publication: boolean;
}

/** Null controls require an explicit choice. A null rule block differs from an inherited override. */
export interface ExamConfigurationDraft {
  marker: string;
  selection: ExamQuestionSelection | null;
  numberOfQuestions: number;
  specificQuestionNumbers: string[];
  maxTimeInMinutes: number;
  schedule: ScheduleDraft | null;
  sendAutomatedResults: boolean | null;
  scoring: ScoringDraft | null;
  publication: PublicationDraft | null;
  problems: ConfigurationProblem[];
}

function validSize({ numberOfQuestions, maxTimeInMinutes }: ConfigurationSource | ExamConfigurationDraft): boolean {
  return Number.isInteger(numberOfQuestions) && numberOfQuestions >= 1 && numberOfQuestions <= 200 &&
    Number.isInteger(maxTimeInMinutes) && maxTimeInMinutes >= 1 && maxTimeInMinutes <= 2_147_483_647;
}

function canSelect(selection: ExamQuestionSelection | null, access: ConfigurationAccess): boolean {
  return selection === 'SHARED_RANDOM' || (selection === 'RANDOM_PER_PARTICIPANT' && access.individual) ||
    (selection === 'FIXED' && access.fixed);
}

function canInvite(mode: InvitationMode | null, access: ConfigurationAccess): boolean {
  return mode === 'DISABLED' || (mode !== null && access.invitations &&
    (mode === 'AS_SOON_AS_ELIGIBLE' || (isTimedInvitation(mode) && access.customWindows)));
}

function copyNumbers(selection: ExamQuestionSelection, count: number, values: readonly string[] | null): string[] | null {
  if (selection !== 'FIXED') return values?.length ? null : [];
  if (!values || values.length !== count ||
    values.some(value => typeof value !== 'string' || /[,\u0000-\u001f\u007f-\u009f\ud800-\udfff]/u.test(value))) return null;
  const numbers = values.map(value => value.trim());
  return numbers.every(value => value.length > 0 && value.length <= 256) && new Set(numbers).size === count
    ? numbers : null;
}

/** Prepare a detached replacement. No current draft, old dates or materialized question IDs are inputs. */
export function projectExamConfiguration(
  source: ConfigurationSource,
  defaults: CreationDefaults,
  inSession: boolean,
  access: ConfigurationAccess,
): ExamConfigurationDraft | null {
  const { numberOfQuestions, maxTimeInMinutes } = source;
  if (!validSize(source) || !defaults?.marker || !Number.isInteger(defaults.validitySeconds) ||
    defaults.validitySeconds < 1 || defaults.validitySeconds > 3650 * 86_400 || !validScoringDefaults(defaults.scoring) ||
    typeof source.inheritScoring !== 'boolean' || typeof source.inheritPublication !== 'boolean' ||
    (source.inheritScoring && source.scoringOverride) || (source.inheritPublication && source.publicationOverride)) return null;

  const problems: ConfigurationProblem[] = [];
  const missing: number[] = [];
  let incompatible = false;
  for (const { field, code, position } of source.problems) {
    if (field === 'questions' && code === 'REFTEST_QUESTIONS_MISSING') {
      if (position == null || !Number.isInteger(position) || position < 0 || position >= numberOfQuestions) return null;
      missing.push(position);
    } else if (field === 'publication' && code === 'REFTEST_PUBLICATION_INVALID') {
      incompatible = true;
    } else if (code === 'FEATURE_DISABLED' || code === 'TEMPLATE_FORBIDDEN') {
      problems.push({ field, code, position: null });
    } else {
      // An unknown refusal or upstream outage cannot be corrected as a missing row.
      return null;
    }
  }
  function available(field: string, permitted: boolean): boolean {
    if (problems.some(problem => problem.field === field)) return false;
    if (!permitted) problems.push({ field, code: 'FEATURE_DISABLED', position: null });
    return permitted;
  }

  const selection = available('questions', canSelect(source.selection, access)) ? source.selection : null;
  const numbers = selection ? copyNumbers(selection, numberOfQuestions, source.specificQuestionNumbers) : [];
  if (!numbers || (selection && selection !== 'FIXED' && missing.length)) return null;
  if (selection === 'FIXED') {
    for (const position of missing) problems.push({ field: 'questions', code: 'REFTEST_QUESTIONS_MISSING', position });
  }

  const mode = source.invitationMode;
  const schedule = available('invitations', canInvite(mode, access)) && mode
    ? freshScheduleDraft(mode, defaults.validitySeconds) : null;
  const results = source.sendAutomatedResults;
  const sendAutomatedResults = available('results', results === false || (results === true && access.results))
    ? results : null;
  const scoring = available('scoring', source.inheritScoring || (!!source.scoringOverride && access.scoring))
    ? newScoringDraft(defaults.scoring, source.scoringOverride) : null;
  if (scoring && !validScoring(scoring)) return null;

  const canPublish = available('publication', source.inheritPublication || (!!source.publicationOverride && access.publication));
  const publication = newPublicationDraft(defaults.publication, inSession, canPublish ? source.publicationOverride : null);
  if (!publication) return null;
  if (canPublish && (incompatible || (publication.override && !allowedPublication(publication, publication.override)))) {
    problems.push({ field: 'publication', code: 'REFTEST_PUBLICATION_INVALID', position: null });
  }
  return {
    marker: defaults.marker, selection, numberOfQuestions, specificQuestionNumbers: numbers, maxTimeInMinutes,
    schedule, sendAutomatedResults, scoring, publication: canPublish ? publication : null, problems,
  };
}

/** Only explicitly reviewed alternatives can replace a restricted choice. Never lose an unresolved number. */
export function resolveConfigurationChoices(
  draft: ExamConfigurationDraft, resets: readonly string[], defaults: CreationDefaults, inSession: boolean,
): ExamConfigurationDraft | null {
  const missing = draft.problems.filter(p => p.code === 'REFTEST_QUESTIONS_MISSING');
  const required = new Set(draft.problems.filter(p => p.code !== 'REFTEST_QUESTIONS_MISSING').map(p => p.field));
  if (resets.length !== required.size || new Set(resets).size !== required.size ||
    resets.some(field => !required.has(field)) || defaults.marker !== draft.marker) return null;
  const result = { ...draft, problems: missing };
  for (const field of required) {
    switch (field) {
      case 'questions':
        if (missing.length) return null;
        result.selection = 'SHARED_RANDOM';
        result.specificQuestionNumbers = [];
        break;
      case 'invitations':
        result.schedule = freshScheduleDraft('DISABLED', defaults.validitySeconds);
        break;
      case 'results': result.sendAutomatedResults = false; break;
      case 'scoring': result.scoring = newScoringDraft(defaults.scoring); break;
      case 'publication': result.publication = newPublicationDraft(defaults.publication, inSession); break;
      default: return null;
    }
  }
  return result;
}

/** Review the reusable subset independently of title, recipients and the new sitting's date requirements. */
export function extractExamConfiguration(
  draft: ExamConfigurationDraft,
  access: ConfigurationAccess,
): ExamConfiguration | null {
  const { selection, numberOfQuestions, maxTimeInMinutes, schedule, sendAutomatedResults, scoring, publication } = draft;
  if (draft.problems.length || !draft.marker || !validSize(draft) || !selection || !canSelect(selection, access) ||
    !schedule || !canInvite(schedule.mode, access) || typeof sendAutomatedResults !== 'boolean' ||
    (sendAutomatedResults && !access.results) || !scoring || !validScoring(scoring) || (scoring.override && !access.scoring) ||
    !publication || !allowedPublication(publication, publication.defaults) ||
    (publication.override && (!access.publication || !allowedPublication(publication, publication.override)))) return null;

  const numbers = copyNumbers(selection, numberOfQuestions, draft.specificQuestionNumbers);
  if (!numbers) return null;
  const config: ExamConfiguration = {
    selection, numberOfQuestions, maxTimeInMinutes, invitationMode: schedule.mode, sendAutomatedResults,
  };
  if (selection === 'FIXED') config.specificQuestionNumbers = numbers;
  if (scoring.override) config.scoringOverride = scoringInput(scoring).scoringOverride;
  if (publication.override) config.publicationOverride = publicationInput(publication).publicationOverride;
  return config;
}

import type {
  ExpectedPublicationDefaultsInput,
  GetPublicationDefaultsQuery,
  PublicationMode,
  RefTestPublicationInput,
} from '../../../../graphql/generated';

type PublicationDefaults = GetPublicationDefaultsQuery['publicationDefaults'];

export interface PublicationDraft {
  inSession: boolean;
  defaults: PublicationDefaults;
  override: RefTestPublicationInput | null;
}

export const publicationModes: readonly PublicationMode[] = ['IMMEDIATE', 'MANUAL', 'SESSION_CLOSE'];

/** Match the scope and the reviewed server choices. A review can never precede its score. */
export function allowedPublication(
  draft: PublicationDraft,
  { score, review }: RefTestPublicationInput,
): boolean {
  return publicationModes.includes(score) && publicationModes.includes(review) &&
    draft.defaults.scoreModes.includes(score) && draft.defaults.reviewModes.includes(review) &&
    (draft.inSession
      ? review !== 'IMMEDIATE'
      : score !== 'SESSION_CLOSE' && review !== 'SESSION_CLOSE' &&
        (review !== 'IMMEDIATE' || score === 'IMMEDIATE'));
}

export function newPublicationDraft(
  defaults: PublicationDefaults | null | undefined,
  inSession: boolean,
  override: RefTestPublicationInput | null = null,
): PublicationDraft | null {
  if (!defaults || !Number.isInteger(defaults.revision) || defaults.revision < 1 ||
    !Array.isArray(defaults.scoreModes) || !Array.isArray(defaults.reviewModes)) return null;
  const { score, review, revision, scoreModes, reviewModes } = defaults;
  const draft = {
    inSession,
    defaults: { score, review, revision, scoreModes: [...scoreModes], reviewModes: [...reviewModes] },
    override: override && { score: override.score, review: override.review },
  };
  return allowedPublication(draft, defaults) ? draft : null;
}

/** Echo only the reviewed pair and revision. Never send mode lists or response metadata. */
export function publicationInput(draft: PublicationDraft): {
  expectedPublicationDefaults: ExpectedPublicationDefaultsInput;
  publicationOverride?: RefTestPublicationInput;
} {
  const { score, review, revision } = draft.defaults;
  return {
    expectedPublicationDefaults: { score, review, revision },
    ...(draft.override ? { publicationOverride: { score: draft.override.score, review: draft.override.review } } : {}),
  };
}

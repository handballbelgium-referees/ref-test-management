import { describe, expect, it } from 'vitest';
import type { GetPublicationDefaultsQuery } from '../../../../graphql/generated';
import { allowedPublication, newPublicationDraft, publicationInput, publicationModes } from './publication-draft';

const defaults: GetPublicationDefaultsQuery['publicationDefaults'] = {
  score: 'IMMEDIATE', review: 'MANUAL', revision: 1,
  scoreModes: [...publicationModes], reviewModes: [...publicationModes],
};

describe('Publication draft', () => {
  it.each([false, true])('checks all nine combinations even if the API supplies extra modes (session %s)', inSession => {
    const draft = newPublicationDraft(defaults, inSession)!;
    const allowed = publicationModes.flatMap(score =>
      publicationModes.filter(review => allowedPublication(draft, { score, review })).map(review => [score, review]));
    expect(allowed).toEqual(inSession ? [
      ['IMMEDIATE', 'MANUAL'], ['IMMEDIATE', 'SESSION_CLOSE'],
      ['MANUAL', 'MANUAL'], ['MANUAL', 'SESSION_CLOSE'],
      ['SESSION_CLOSE', 'MANUAL'], ['SESSION_CLOSE', 'SESSION_CLOSE'],
    ] : [
      ['IMMEDIATE', 'IMMEDIATE'], ['IMMEDIATE', 'MANUAL'], ['MANUAL', 'MANUAL'],
    ]);
  });

  it('rejects incomplete or inconsistent defaults and applies server mode restrictions', () => {
    expect(newPublicationDraft(undefined, true)).toBeNull();
    expect(newPublicationDraft({ ...defaults, revision: 0 }, false)).toBeNull();
    expect(newPublicationDraft({ ...defaults, reviewModes: [] }, true)).toBeNull();
    expect(newPublicationDraft({ ...defaults, review: 'IMMEDIATE' }, true)).toBeNull();
    const draft = newPublicationDraft({ ...defaults, scoreModes: ['IMMEDIATE'] }, true)!;
    expect(allowedPublication(draft, { score: 'MANUAL', review: 'MANUAL' })).toBe(false);
  });

  it('snapshots only the expected values, revision and any explicit override', () => {
    const draft = newPublicationDraft(defaults, false)!;
    const expectedPublicationDefaults = { score: 'IMMEDIATE', review: 'MANUAL', revision: 1 };
    expect(publicationInput(draft)).toEqual({ expectedPublicationDefaults });
    draft.override = { score: 'MANUAL', review: 'MANUAL' };
    const input = publicationInput(draft);
    draft.override.score = 'IMMEDIATE';
    expect(input).toEqual({ expectedPublicationDefaults, publicationOverride: { score: 'MANUAL', review: 'MANUAL' } });
  });

  it('detaches both mode lists and keeps a visible incompatible pair for correction', () => {
    const source = { ...defaults, scoreModes: [...defaults.scoreModes], reviewModes: [...defaults.reviewModes] };
    const override = { score: 'IMMEDIATE', review: 'SESSION_CLOSE', __typename: 'Rules' } as const;
    const draft = newPublicationDraft(source, false, override)!;
    source.scoreModes.length = 0;
    source.reviewModes.length = 0;
    expect(draft.defaults).toStrictEqual(defaults);
    expect(draft.override).toStrictEqual({ score: 'IMMEDIATE', review: 'SESSION_CLOSE' });
    expect(allowedPublication(draft, draft.override!)).toBe(false);
  });
});

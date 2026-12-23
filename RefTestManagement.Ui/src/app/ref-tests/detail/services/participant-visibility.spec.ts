import { describe, expect, it } from 'vitest';
import { participantVisibility } from './participant-visibility';

const masked = {
  isAnonymized: true, firstName: '***', lastName: '***', name: '*** ***',
  email: '***', rejectionReason: null,
};

describe('participant visibility from a fresh projection', () => {
  it('T89-02 protects contradictory or incomplete masking evidence', () => {
    expect(participantVisibility({ isAnonymized: true })).toBe('uncertain');
    expect(participantVisibility({ ...masked, isAnonymized: false })).toBe('uncertain');
    expect(participantVisibility({ ...masked, rejectionReason: undefined })).toBe('uncertain');
    expect(participantVisibility({ ...masked, firstName: 'Synthetic' })).toBe('uncertain');
  });

  it('T89-03 confirms the mask independently of edit completeness', () => {
    expect(participantVisibility(masked)).toBe('masked');
  });

  it('T89-05 distinguishes an ordinary partial refresh from a potential retirement', () => {
    expect(participantVisibility({ isAnonymized: false, firstName: 'Synthetic' })).toBe('ordinary');
    expect(participantVisibility({})).toBe('ordinary');
  });
});

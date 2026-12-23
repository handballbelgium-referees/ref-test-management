import { expect, it } from 'vitest';
import { configurationAvailable, notificationFields } from './edit-eligibility';

it.each(['IN_PROGRESS', 'COMPLETED'] as const)('ends configuration but preserves permitted results for %s', status => {
  const record = { status, invitationSent: false, resultsSent: false };
  expect(configurationAvailable(record)).toBe(false);
  expect(notificationFields(record)).toEqual({ invitations: false, results: true, available: true });
  expect(notificationFields({ ...record, resultsSent: true }).available).toBe(false);
});

it('distinguishes partial notification eligibility from terminal loss', () => {
  const record = { status: 'PENDING' as const, invitationSent: false, resultsSent: true };
  expect(configurationAvailable(record)).toBe(true);
  expect(notificationFields(record)).toEqual({ invitations: true, results: false, available: true });
  expect(notificationFields({ ...record, status: 'EXPIRED', resultsSent: false }).available).toBe(false);
  expect(notificationFields({ ...record, isAnonymized: true }).available).toBe(false);
  expect(configurationAvailable({ ...record, isAnonymized: true })).toBe(false);
});

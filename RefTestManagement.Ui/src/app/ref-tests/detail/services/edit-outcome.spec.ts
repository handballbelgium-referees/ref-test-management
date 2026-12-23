import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { expect, it } from 'vitest';
import { editFailure, editPayload } from './edit-outcome';

const config = 'updateRefTestConfiguration';
const notifications = 'updateRefTestNotificationSettings';
const issue = (code: string) => ({ message: 'Localized', extensions: { code } });
const rejection = (code: string) => new CombinedGraphQLErrors({ errors: [issue(code)] });
const refTest = { id: 'one', editRevision: '2' };

it.each(['INVALID_QUESTION_SELECTION', 'INVALID_DURATION', 'AMBIGUOUS_TITLE'])(
  'identifies a single configuration rejection %s', code => {
    expect(editFailure(config, rejection(code)).outcome).toBe('rejected');
    expect(editFailure(notifications, rejection(code)).outcome).toBe('unknown');
  });

it('keeps transport failures, contradictory data and mixed errors uncertain', () => {
  const invalid = issue('INVALID_QUESTION_SELECTION');
  for (const error of [
    new Error('INVALID_DURATION'), rejection('UNKNOWN'),
    new CombinedGraphQLErrors({ errors: [invalid, issue('CONCURRENT_MODIFICATION')] }),
    new CombinedGraphQLErrors({ errors: [{ ...invalid, path: [notifications] }] }),
    new CombinedGraphQLErrors({ errors: [invalid], data: { [config]: { refTest } } }),
  ]) expect(editFailure(config, error).outcome).toBe('unknown');
});

for (const field of [config, notifications] as const) {
  it('only accepts an unambiguous result for ' + field, () => {
    expect(editFailure(field, rejection('CONCURRENT_MODIFICATION')).outcome).toBe('conflict');
    const errors = [{ message: 'Missing', __typename: 'RefTestNotFoundError' }];
    expect(editPayload(field, { [field]: { refTest, errors: [] } }, 'one')).toBe('success');
    expect(editPayload(field, { [field]: { refTest: null, errors } }, 'one')).toBe('rejected');
    expect(editPayload(field, { [field]: { refTest, errors } }, 'one')).toBe('unknown');
    expect(editPayload(field, { [field]: { refTest, errors: [] } }, 'two')).toBe('unknown');
    expect(editPayload(field, {}, 'one')).toBe('unknown');
  });
}

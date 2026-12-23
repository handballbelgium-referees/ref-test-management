import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { expect, it } from 'vitest';
import type { GetRefTestByIdQuery } from '../../../../../graphql/generated';
import { detailState, questionFailure } from './ref-test-detail-data';

const empty = { refreshing: false, retry: false };
const record = { __typename: 'RefTest', id: 'one' } as Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;
const ready = { ...empty, record };

it('only retains an existing record inside the same refreshing watch', () => {
  expect(detailState(empty, { loading: true }).record).toBeUndefined();
  expect(detailState(ready, { loading: true })).toEqual({ ...ready, refreshing: true });
  const changed = { ...record, isAnonymized: true };
  expect(detailState(ready, { loading: false, data: { refTest: changed } }).record).toBe(changed);
});

it.each([0, 408, 429, 503])('offers retry for a temporary failure %i', status => {
  const failed = detailState(ready, { loading: false, error: { status } });
  expect(failed).toEqual({ ...ready, retry: true });
  expect(detailState(failed, { loading: false, data: { refTest: record } })).toEqual(ready);
});

it.each([401, 403, 404, undefined])('retires the record on a terminal or unknown error %s', status => {
  expect(detailState(ready, { loading: false, error: { status } })).toEqual(empty);
});

it('retains the last good record without enabling save after an incomplete read or transport interruption', () => {
  for (const result of [{ incomplete: true }, { error: new TypeError() }]) {
    expect(detailState(ready, { loading: false, ...result })).toEqual({ ...ready, retry: true });
  }
});

it('recovers only isolated question service errors, independently of message text', () => {
  const path = ['refTest', 'questions'];
  const legacy = { message: 'Unavailable', path };
  const classified = { message: 'Temporary', path, extensions: { code: 'QUESTIONS_UNAVAILABLE' } };
  const denied = { ...legacy, extensions: { code: 'FORBIDDEN' } };
  const wrap = (errors: (typeof legacy)[]) => new CombinedGraphQLErrors({ errors });
  expect(questionFailure(wrap([classified]))).toBe('temporary');
  expect(questionFailure(wrap([legacy]))).toBe('verify');
  expect(questionFailure(wrap([classified, denied]))).toBeUndefined();
  expect(questionFailure(wrap([{ ...classified, path: ['refTest'] }]))).toBeUndefined();
});

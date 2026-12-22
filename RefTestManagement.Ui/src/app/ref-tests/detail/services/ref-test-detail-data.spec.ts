import { expect, it } from 'vitest';
import type { GetRefTestByIdQuery } from '../../../../../graphql/generated';
import { detailState } from './ref-test-detail-data';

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

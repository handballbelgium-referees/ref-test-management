import { describe, expect, it } from 'vitest';
import { planRefTestCacheUpdate } from '../../services/ref-test-cache-planner';
import { RefTestFilterState } from './ref-test-filter-state';
import { RefTestQueryBuilder } from './ref-test-query-builder';
import type { IRefTestFilter } from './types';

// The date picker serializes local midnight, including when the device is outside Belgium.
function pick(day: string): string {
  return new Date(day + 'T00:00:00').toISOString();
}

describe.each(['started', 'completed', 'scheduled'] as const)('%s date range', (field) => {
  const builder = new RefTestQueryBuilder();
  const key = `${field}At` as const;

  function selected(after?: string, before?: string): IRefTestFilter {
    const state = new RefTestFilterState();
    state.setDateRange(field, after, before);
    return state.filter();
  }

  function countChange(filter: IRefTestFilter, from: string | null, to: string | null) {
    const row = { __typename: 'RefTest', id: 'example', status: 'PENDING' } as const;
    const plan = planRefTestCacheUpdate({
      id: row.id, filter, cachedLists: new Map(), staleCreatedAt: new Map(),
      before: { ...row, [key]: from }, after: { ...row, [key]: to },
      patch: { [key]: to }, beforeIsAbsent: false, afterIsAbsent: false, isDeleted: false,
    });
    return [plan.countDeltas.get(undefined), plan.countDeltas.get('PENDING')];
  }

  it.each([
    ['2027-01-03', '2027-01-02T23:00:00.000Z', '2027-01-03T23:00:00.000Z'],
    ['2027-07-04', '2027-07-03T22:00:00.000Z', '2027-07-04T22:00:00.000Z'],
    ['2027-03-28', '2027-03-27T23:00:00.000Z', '2027-03-28T22:00:00.000Z'],
    ['2027-10-31', '2027-10-30T22:00:00.000Z', '2027-10-31T23:00:00.000Z'],
  ])('includes every instant on %s in Brussels for queries and live counts', (day, gte, lt) => {
    const date = pick(day);
    const filter = selected(date, date);
    expect(builder.buildWhereFilter(filter)).toEqual({ [key]: { gte, lt } });

    const earlier = new Date(Date.parse(gte) - 1).toISOString();
    const last = new Date(Date.parse(lt) - 1).toISOString().replace('.999Z', '.9999999Z');
    expect(countChange(filter, earlier, gte)).toEqual([1, 1]);
    expect(countChange(filter, earlier, gte.slice(0, -1))).toEqual([1, 1]);
    expect(countChange(filter, gte, last)).toEqual([0, 0]);
    expect(countChange(filter, last, lt)).toEqual([-1, -1]);
    expect(countChange(filter, null, lt)).toEqual([0, 0]);
    expect(filter[`${field}After`]).toBe(date);
    expect(filter[`${field}Before`]).toBe(date);
  });

  it('resolves each end independently across a clock change and supports clearing either side', () => {
    const start = pick('2027-03-27');
    const end = pick('2027-03-29');
    const gte = '2027-03-26T23:00:00.000Z';
    const lt = '2027-03-29T22:00:00.000Z';
    expect(builder.buildWhereFilter(selected(start, end))).toEqual({ [key]: { gte, lt } });
    expect(builder.buildWhereFilter(selected(start, ''))).toEqual({ [key]: { gte } });
    expect(builder.buildWhereFilter(selected('', end))).toEqual({ [key]: { lt } });
    expect(builder.buildWhereFilter(selected('', ''))).toBeUndefined();
    expect(countChange(selected(start), null, lt)).toEqual([1, 1]);
    expect(countChange(selected(undefined, end), null, gte)).toEqual([1, 1]);
    expect(countChange(selected('', ''), null, gte)).toEqual([0, 0]);
  });

  it('keeps date-only values on their stated day through year rollover', () => {
    const filter = selected('2027-12-31', '2027-12-31');
    expect(builder.buildWhereFilter(filter)?.[key]).toEqual({
      gte: '2027-12-30T23:00:00.000Z',
      lt: '2027-12-31T23:00:00.000Z',
    });
  });
});

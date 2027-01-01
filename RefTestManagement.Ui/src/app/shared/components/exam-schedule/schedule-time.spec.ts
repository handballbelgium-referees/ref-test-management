import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  formatScheduleTime,
  freshScheduleDraft,
  resolveSchedule,
  scheduleDraft,
  ScheduleDraft,
  schedulePreview,
  seedValidity,
  StaffSchedule,
} from './schedule-time';

describe('Exam schedule times', () => {
  const brussels: ScheduleDraft = {
    ...scheduleDraft(), immediate: false, opensAt: '2027-02-11T09:00',
  };
  const existing: StaffSchedule = {
    mode: 'AT_OPENING', timeZoneId: 'Europe/Brussels', opensAtUtc: '2027-01-30T08:00:00Z',
    startBeforeUtc: '2027-02-04T08:00:00Z', invitationAtUtc: '2027-01-30T08:00:00Z',
    validitySeconds: null,
  };

  beforeEach(() => {
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse('2027-02-01T08:00:00Z'));
  });
  afterEach(() => { vi.restoreAllMocks(); });

  it.each(['AT_OPENING', 'SCHEDULED'] as const)('requires a new opening when copying %s', mode => {
    const draft = freshScheduleDraft(mode, 93_784);
    expect(draft).toMatchObject({
      mode, immediate: false, fixed: false, opensAt: '', startBefore: '', invitationAt: '',
      opensAtOffset: '', startBeforeOffset: '', invitationAtOffset: '',
      days: 1, hours: 2, minutes: 3, seconds: 4, defaultValiditySeconds: 93_784,
    });
    expect(schedulePreview(draft).errors.map(error => error.field))
      .toEqual(mode === 'SCHEDULED' ? ['opensAt', 'invitationAt'] : ['opensAt']);
    const filled = { ...draft, opensAt: '2027-02-11T09:00', invitationAt: '2027-02-10T09:00' };
    expect(resolveSchedule(filled)?.opensAt).toBe('2027-02-11T09:00:00+01:00');
    expect(resolveSchedule({ ...filled, immediate: true })).toBeNull();
  });

  it('preserves ordinary immediate choices outside a copied schedule', () => {
    expect(resolveSchedule({ ...scheduleDraft(), mode: 'AT_OPENING' })?.mode).toBe('AT_OPENING');
    for (const mode of ['DISABLED', 'AS_SOON_AS_ELIGIBLE'] as const) {
      expect(resolveSchedule(freshScheduleDraft(mode, 60))).toStrictEqual({
        mode, timeZoneId: 'Europe/Brussels', validity: 'PT60S',
      });
    }
  });

  it('waits for the creator default, then refreshes only the untouched window down to the second', () => {
    const pending: ScheduleDraft = {
      ...scheduleDraft(undefined, 0), mode: 'SCHEDULED', immediate: false,
      invitationAt: '2027-10-31T02:05', invitationAtOffset: '+02:00',
      opensAt: '2027-10-31T02:15', opensAtOffset: '+01:00',
    };
    expect(resolveSchedule(pending)).toBeNull();
    const seeded = seedValidity(pending, 93_784);
    expect(seeded).toEqual({ ...pending, days: 1, hours: 2, minutes: 3, seconds: 4, defaultValiditySeconds: 93_784 });
    expect(resolveSchedule(seeded)).toEqual({
      mode: 'SCHEDULED', timeZoneId: 'Europe/Brussels', validity: 'PT93784S',
      opensAt: '2027-10-31T02:15:00+01:00', invitationAt: '2027-10-31T02:05:00+02:00',
    });
    expect(seedValidity(seeded, 93_784)).toBe(seeded);
    expect(resolveSchedule(seedValidity(seeded, 1))?.validity).toBe('PT1S');
  });

  it('leaves explicit deadlines, changed durations and stored sessions untouched on refresh', () => {
    const fixed = { ...brussels, fixed: true, startBefore: '2027-02-13T10:00:15' };
    const edited = { ...brussels, seconds: 42 };
    const saved = scheduleDraft({ ...existing, validitySeconds: 432_000 });
    for (const draft of [edited, saved, scheduleDraft(existing)]) {
      expect(seedValidity(draft, 60)).toBe(draft);
    }
    const refreshed = seedValidity(fixed, 60);
    expect(resolveSchedule(refreshed)?.startBefore).toBe('2027-02-13T10:00:15+01:00');
    expect(resolveSchedule({ ...refreshed, fixed: false })?.validity).toBe('PT60S');
    const manual = { ...fixed, seconds: 42, defaultValiditySeconds: null };
    expect(seedValidity(manual, 60)).toBe(manual);
    expect(resolveSchedule(saved, existing.opensAtUtc)?.validity).toBe('PT432000S');
  });

  it('lets the server anchor immediate opening and omits dispatch when mail is disabled', () => {
    const draft = scheduleDraft();
    expect(resolveSchedule(draft)).toEqual({
      mode: 'DISABLED', timeZoneId: 'Europe/Brussels', validity: 'PT604800S',
    });
    expect(resolveSchedule({ ...brussels, invitationAt: 'invalid' })).toEqual({
      mode: 'DISABLED', timeZoneId: 'Europe/Brussels',
      opensAt: '2027-02-11T09:00:00+01:00', validity: 'PT604800S',
    });
  });

  it('can invite ten days in advance, with seven days to start from opening', () => {
    const draft: ScheduleDraft = {
      ...brussels, mode: 'SCHEDULED', invitationAt: '2027-02-01T09:00',
    };
    expect(schedulePreview(draft)).toMatchObject({
      input: { invitationAt: '2027-02-01T09:00:00+01:00' },
      opening: '2027-02-11T08:00:00.000Z',
      deadline: '2027-02-18T08:00:00.000Z',
    });
    expect(resolveSchedule({ ...draft, invitationAt: draft.opensAt })).toBeTruthy();
    expect(resolveSchedule({ ...draft, invitationAt: '2027-02-11T09:00:01' })).toBeNull();
    expect(resolveSchedule({ ...draft, mode: 'AS_SOON_AS_ELIGIBLE' })).not.toHaveProperty('invitationAt');
    expect(schedulePreview({ ...draft, mode: 'AT_OPENING' }).invitation).toBe('2027-02-11T08:00:00.000Z');
  });

  it('rejects gaps, invalid calendar values and normalized browser dates', () => {
    for (const opensAt of ['2027-03-28T02:30', '2027-02-29T15:15', '2027-05-01T24:00', '']) {
      expect(resolveSchedule({ ...brussels, opensAt })).toBeNull();
    }
  });

  it('shows UTC schedules in Brussels without changing any saved instant across a DST change', () => {
    const saved: StaffSchedule = {
      ...existing, timeZoneId: 'UTC', mode: 'SCHEDULED',
      invitationAtUtc: '2027-03-26T14:25:32Z',
      opensAtUtc: '2027-03-27T09:10:17Z',
      startBeforeUtc: '2027-03-29T11:03:05Z',
    };
    const draft = scheduleDraft(saved);
    expect(draft).toMatchObject({
      invitationAt: '2027-03-26T15:25:32',
      opensAt: '2027-03-27T10:10:17',
      startBefore: '2027-03-29T13:03:05',
    });
    expect(resolveSchedule(draft)).toEqual({
      mode: 'SCHEDULED', timeZoneId: 'Europe/Brussels',
      invitationAt: '2027-03-26T15:25:32+01:00',
      opensAt: '2027-03-27T10:10:17+01:00',
      startBefore: '2027-03-29T13:03:05+02:00',
    });
  });

  it('requires an explicit offset for every repeated time and compares instants across the fold', () => {
    const draft: ScheduleDraft = {
      ...brussels, mode: 'SCHEDULED', fixed: true, opensAt: '2027-10-31T02:45',
      invitationAt: '2027-10-31T02:30', startBefore: '2027-10-31T02:15',
    };
    const preview = schedulePreview(draft);
    expect(preview.input).toBeNull();
    expect(preview.errors.map(error => error.reason)).toEqual(['fold', 'fold', 'fold']);
    expect(preview.offsets.opensAt).toEqual(['+02:00', '+01:00']);
    const resolved = {
      ...draft, opensAtOffset: '+02:00', startBeforeOffset: '+01:00', invitationAtOffset: '+02:00',
    };
    expect(resolveSchedule(resolved)).toEqual({
      mode: 'SCHEDULED', timeZoneId: 'Europe/Brussels', opensAt: '2027-10-31T02:45:00+02:00',
      invitationAt: '2027-10-31T02:30:00+02:00', startBefore: '2027-10-31T02:15:00+01:00',
    });
    expect(resolveSchedule({ ...resolved, invitationAtOffset: '+01:00' })).toBeNull();
    expect(resolveSchedule({ ...resolved, opensAtOffset: '+01:00' })).toBeNull();
  });

  it.each([
    ['2027-03-25T09:00', '2027-04-01T09:00', '10:00:00', '+02:00'],
    ['2027-10-28T09:00', '2027-11-04T09:00', '08:00:00', '+01:00'],
  ])('keeps elapsed validity at 168 hours from %s while a fixed deadline uses its own offset',
    (opensAt, startBefore, localTime, offset) => {
      const draft = { ...brussels, opensAt, startBefore };
      const { opening, deadline } = schedulePreview(draft);
      expect(Date.parse(deadline!) - Date.parse(opening!)).toBe(168 * 3600_000);
      for (const locale of ['en', 'nl', 'de', 'fr']) {
        const rendered = formatScheduleTime(deadline, locale);
        expect(rendered).toContain(localTime);
        expect(rendered).toContain('Europe/Brussels (UTC' + offset + ')');
      }
      const fixed = resolveSchedule({ ...draft, fixed: true });
      expect(fixed?.startBefore).toBe(startBefore + ':00' + offset);
      expect(fixed).not.toHaveProperty('validity');
    });

  it('does not backdate an opening or accept an elapsed or contradictory cutoff', () => {
    const draft = scheduleDraft(existing);
    expect(resolveSchedule(draft)).toBeNull();
    expect(resolveSchedule(draft, existing.opensAtUtc)?.opensAt).toBe('2027-01-30T09:00:00+01:00');
    expect(resolveSchedule({ ...draft, startBefore: '2027-02-01T09:00' }, existing.opensAtUtc)).toBeNull();
    expect(resolveSchedule({ ...brussels, fixed: true, startBefore: brussels.opensAt })).toBeNull();
    expect(resolveSchedule({ ...draft, immediate: true })).not.toHaveProperty('opensAt');
  });

  it('preserves fractional legacy openings and saved second-occurrence times', () => {
    const legacy = {
      ...existing, opensAtUtc: '2027-01-30T08:00:00.3501234Z', startBeforeUtc: '2027-02-04T08:00:00.0000123Z',
    };
    const resolved = schedulePreview(scheduleDraft(legacy), legacy.opensAtUtc);
    expect(resolved.input?.opensAt).toBe('2027-01-30T09:00:00.3501234+01:00');
    expect(resolved.opening).toBe('2027-01-30T08:00:01.000Z');
    expect(resolved.input?.startBefore).toBe('2027-02-04T09:00:01+01:00');
    expect(formatScheduleTime(legacy.opensAtUtc, 'fr')).toContain('09:00:00,3501234');
    const saved = { ...existing, timeZoneId: 'UTC', opensAtUtc: '2027-10-31T01:30:00Z', validitySeconds: 90061 };
    const draft = scheduleDraft(saved);
    expect(draft).toMatchObject({ days: 1, hours: 1, minutes: 1, seconds: 1, opensAtOffset: '+01:00' });
    expect(resolveSchedule(draft)).toMatchObject({ opensAt: '2027-10-31T02:30:00+01:00', validity: 'PT90061S' });
  });

  it('limits validity to positive whole seconds without overflowing the persisted range', () => {
    for (const invalid of [{ days: 0 }, { hours: 24 }, { days: -1 }, { days: 3651 }, { seconds: 0.1 },
      { seconds: 60 }, { minutes: NaN }, { opensAt: '9999-12-31T22:00' }]) {
      expect(resolveSchedule({ ...brussels, ...invalid })).toBeNull();
    }
    expect(resolveSchedule({ ...brussels, days: 0, seconds: 1 })?.validity).toBe('PT1S');
  });
});

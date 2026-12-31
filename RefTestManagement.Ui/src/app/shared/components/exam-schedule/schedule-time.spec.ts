import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  formatScheduleTime,
  resolveSchedule,
  scheduleDraft,
  ScheduleDraft,
  schedulePreview,
  StaffSchedule,
} from './schedule-time';

describe('Exam schedule times', () => {
  const brussels: ScheduleDraft = {
    ...scheduleDraft(), timeZoneId: 'Europe/Brussels', immediate: false, opensAt: '2027-02-11T09:00',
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

  it('lets the server anchor immediate opening and omits dispatch when mail is disabled', () => {
    const draft = scheduleDraft();
    expect(draft.timeZoneId).toBe(Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC');
    expect(resolveSchedule(draft)).toEqual({
      mode: 'DISABLED', timeZoneId: draft.timeZoneId, validity: 'PT604800S',
    });
    expect(resolveSchedule({ ...brussels, invitationAt: 'invalid' })).toEqual({
      mode: 'DISABLED', timeZoneId: brussels.timeZoneId,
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

  it('rejects gaps, invalid calendar values, invalid zones and normalized browser dates', () => {
    for (const opensAt of ['2027-03-28T02:30', '2027-02-29T15:15', '2027-05-01T24:00', '']) {
      expect(resolveSchedule({ ...brussels, opensAt })).toBeNull();
    }
    for (const timeZoneId of ['Invalid/Zone', '', '+01:00']) {
      expect(resolveSchedule({ ...brussels, timeZoneId })).toBeNull();
    }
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
        const rendered = formatScheduleTime(deadline, brussels.timeZoneId, locale);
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
    expect(formatScheduleTime(legacy.opensAtUtc, 'UTC', 'fr')).toContain('08:00:00,3501234');
    const saved = { ...existing, opensAtUtc: '2027-10-31T01:30:00Z', validitySeconds: 90061 };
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

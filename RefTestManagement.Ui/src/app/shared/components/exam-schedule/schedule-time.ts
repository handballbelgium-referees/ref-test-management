import type { RefTestScheduleInput, StaffScheduleFragment } from '../../../../../graphql/generated';

export type StaffSchedule = StaffScheduleFragment;

export interface ScheduleDraft {
  mode: RefTestScheduleInput['mode'];
  timeZoneId: string;
  immediate: boolean;
  fixed: boolean;
  opensAt: string;
  opensAtOffset: string;
  startBefore: string;
  startBeforeOffset: string;
  invitationAt: string;
  invitationAtOffset: string;
  days: number;
  hours: number;
  minutes: number;
  seconds: number;
}

export type ScheduleTimeField = 'opensAt' | 'startBefore' | 'invitationAt';
type ScheduleError = {
  field: ScheduleTimeField | 'timeZoneId' | 'validity';
  reason: 'zone' | 'date' | 'gap' | 'fold' | 'past' | 'late' | 'closed' | 'interval';
};

const day = 86_400;
const second = 1000;

function zoneFormatter(timeZone: string) {
  try {
    // Intl also accepts numeric offsets on some platforms. Only named zones are valid here.
    if (!/^[A-Za-z]/.test(timeZone) || timeZone.length > 128) return null;
    return new Intl.DateTimeFormat('en-US', { timeZone, timeZoneName: 'longOffset' });
  } catch {
    return null;
  }
}

function offsetAt(instant: number, zone: Intl.DateTimeFormat): string {
  const name = zone.formatToParts(instant).find(part => part.type === 'timeZoneName')?.value;
  return name === 'GMT' ? '+00:00' : name?.replace(/^GMT/, '') ?? '';
}

// Legacy timestamps may have more precision than a JavaScript Date.
function fractionOf(instant: string): string {
  const digits = instant.match(/\.(\d+)/)?.[1];
  return digits && /[1-9]/.test(digits) ? digits : '';
}

function civil(instant: string | null | undefined, zone: Intl.DateTimeFormat | null) {
  if (!instant || !zone || !Number.isFinite(Date.parse(instant))) return { time: '', offset: '' };
  const utc = Date.parse(instant);
  const offset = offsetAt(utc, zone);
  if (!/^[+-]\d\d:\d\d$/.test(offset)) return { time: '', offset: '' };
  const [hours, minutes] = offset.slice(1).split(':').map(Number);
  const shift = (hours * 60 + minutes) * 60 * second * (offset.startsWith('-') ? -1 : 1);
  return { time: new Date(utc + shift).toISOString().slice(0, 19), offset };
}

/** Keep the original civil times and offset choices when editing a saved window. */
export function scheduleDraft(current?: StaffSchedule | null): ScheduleDraft {
  const timeZoneId = current?.timeZoneId ?? (Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC');
  const zone = zoneFormatter(timeZoneId);
  const opening = civil(current?.opensAtUtc, zone);
  // A legacy deadline must not get shorter when first edited at whole-second precision.
  const cutoff = current?.startBeforeUtc;
  const deadline = civil(cutoff && Number.isFinite(Date.parse(cutoff)) && fractionOf(cutoff)
    ? new Date((Math.floor(Date.parse(cutoff) / second) + 1) * second).toISOString()
    : cutoff, zone);
  const invitation = civil(current?.invitationAtUtc, zone);
  const validity = current?.validitySeconds ?? 7 * day;
  return {
    mode: current?.mode ?? 'DISABLED',
    timeZoneId,
    immediate: !current,
    fixed: !!current && current.validitySeconds == null,
    opensAt: opening.time,
    opensAtOffset: opening.offset,
    startBefore: deadline.time,
    startBeforeOffset: deadline.offset,
    invitationAt: invitation.time,
    invitationAtOffset: invitation.offset,
    days: Math.floor(validity / day),
    hours: Math.floor(validity / 3600) % 24,
    minutes: Math.floor(validity / 60) % 60,
    seconds: validity % 60,
  };
}

/** Render the offset at this instant, which can differ between opening and cutoff. */
export function formatScheduleTime(instant: string | null | undefined, zone: string, locale: string): string {
  if (!instant || !Number.isFinite(Date.parse(instant))) return '';
  const formatter = zoneFormatter(zone);
  if (!formatter) return instant;
  const utc = Date.parse(instant);
  const display = new Intl.DateTimeFormat(locale || 'en', {
    timeZone: zone, dateStyle: 'medium', timeStyle: 'medium', hourCycle: 'h23',
  });
  const fraction = fractionOf(instant);
  let local = display.format(utc);
  if (fraction) {
    const decimal = new Intl.NumberFormat(locale || 'en').formatToParts(0.1)
      .find(part => part.type === 'decimal')?.value ?? '.';
    local = display.formatToParts(utc)
      .map(part => part.type === 'second' ? part.value + decimal + fraction : part.value).join('');
  }
  return local + ' · ' + zone + ' (UTC' + offsetAt(utc, formatter) + ')';
}

/** Check both sides of a transition, then verify every candidate at its actual instant.
 * A missing hour has no valid offset. A repeated hour must never default to either side. */
function offsetsFor(wall: string, zone: Intl.DateTimeFormat): string[] {
  const naive = Date.parse(wall + 'Z');
  const offsets = [-1, 0, 1].map(delta => offsetAt(naive + delta * day * second, zone));
  return [...new Set(offsets)].filter(offset => {
    const instant = Date.parse(wall + offset);
    return Number.isFinite(instant) && offsetAt(instant, zone) === offset;
  });
}

/** Use the same validation for the preview and the submitted GraphQL input.
 * The server resolves immediate opening on confirmation, never from this local estimate. */
export function schedulePreview(draft: ScheduleDraft, currentOpening?: string | null, now = Date.now()) {
  const errors: ScheduleError[] = [];
  const offsets: Record<ScheduleTimeField, string[]> = { opensAt: [], startBefore: [], invitationAt: [] };
  const zone = zoneFormatter(draft.timeZoneId);
  if (!zone) errors.push({ field: 'timeZoneId', reason: 'zone' });

  function resolve(field: ScheduleTimeField): string | undefined {
    if (!zone) return;
    const value = draft[field];
    const wall = value.length === 16 ? value + ':00' : value;
    const naive = Date.parse(wall + 'Z');
    if (!Number.isFinite(naive) || new Date(naive).toISOString().slice(0, 19) !== wall) {
      errors.push({ field, reason: 'date' });
      return;
    }
    const choices = offsetsFor(wall, zone);
    offsets[field] = choices;
    const offset = choices.length === 1 ? choices[0] : draft[`${field}Offset`];
    if (!choices.includes(offset)) {
      errors.push({ field, reason: choices.length ? 'fold' : 'gap' });
      return;
    }
    const instant = wall + offset;
    const year = new Date(instant).getUTCFullYear();
    if (year < 1000 || year > 9999) {
      errors.push({ field, reason: 'date' });
      return;
    }
    return instant;
  }

  const clock = Math.floor(now / second) * second;
  const opensAt = draft.immediate ? undefined : resolve('opensAt');
  const chosen = draft.immediate ? clock : Date.parse(opensAt ?? '');
  const retained = opensAt && currentOpening && chosen === Math.floor(Date.parse(currentOpening) / second) * second;
  const fraction = retained ? fractionOf(currentOpening) : '';
  const opening = fraction ? chosen + second : chosen;
  if (opening < clock && !retained) errors.push({ field: 'opensAt', reason: 'past' });
  const invitationAt = draft.mode === 'SCHEDULED' ? resolve('invitationAt') : undefined;
  if (invitationAt && Date.parse(invitationAt) > opening) {
    errors.push({ field: 'invitationAt', reason: 'late' });
  }

  const startBefore = draft.fixed ? resolve('startBefore') : undefined;
  const { days, hours, minutes, seconds } = draft;
  const validity = days * day + hours * 3600 + minutes * 60 + seconds;
  const deadline = draft.fixed ? Date.parse(startBefore ?? '') : opening + validity * second;
  if (!draft.fixed && (![days, hours, minutes, seconds].every(Number.isInteger) ||
    days < 0 || hours < 0 || hours > 23 || minutes < 0 || minutes > 59 || seconds < 0 || seconds > 59 ||
    validity < 1 || validity > 3650 * day || deadline > Date.UTC(9999, 11, 31, 23, 59, 59))) {
    errors.push({ field: 'validity', reason: 'interval' });
  } else if (deadline <= clock || deadline <= opening) {
    errors.push({ field: draft.fixed ? 'startBefore' : 'validity', reason: 'closed' });
  }

  // A legacy opening can contain subsecond ticks. Preserve them exactly for server-side
  // recognition of the unchanged opening, without accepting new fractional inputs.
  const input: RefTestScheduleInput | null = errors.length ? null : {
    mode: draft.mode,
    timeZoneId: draft.timeZoneId,
    ...(opensAt && { opensAt: fraction ? opensAt.slice(0, 19) + '.' + fraction + opensAt.slice(19) : opensAt }),
    ...(invitationAt && { invitationAt }),
    ...(draft.fixed ? { startBefore } : { validity: 'PT' + validity + 'S' }),
  };
  return {
    input, errors, offsets,
    opening: input ? new Date(opening).toISOString() : null,
    deadline: input ? new Date(deadline).toISOString() : null,
    invitation: input && draft.mode === 'AT_OPENING' ? new Date(opening).toISOString() : invitationAt,
  };
}

export function resolveSchedule(draft: ScheduleDraft, currentOpening?: string | null): RefTestScheduleInput | null {
  return schedulePreview(draft, currentOpening).input;
}

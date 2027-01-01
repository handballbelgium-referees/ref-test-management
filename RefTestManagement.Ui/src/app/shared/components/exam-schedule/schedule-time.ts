import type { RefTestScheduleInput, StaffScheduleFragment } from '../../../../../graphql/generated';
import { brusselsTimeZone, offsetAt, offsetsFor, parseTimestamp } from '../../utils/brussels-time';

export type StaffSchedule = StaffScheduleFragment;

export interface ScheduleDraft {
  mode: RefTestScheduleInput['mode'];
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
  /** Last creator default. Saved and manually edited windows have no default to refresh. */
  defaultValiditySeconds: number | null;
  /** A copied timed invitation needs a new, explicit opening for this sitting. */
  requireTimedOpening?: boolean;
}

export type ScheduleTimeField = 'opensAt' | 'startBefore' | 'invitationAt';
type ScheduleError = {
  field: ScheduleTimeField | 'validity';
  reason: 'date' | 'gap' | 'fold' | 'past' | 'future' | 'late' | 'closed' | 'interval';
};

const day = 86_400;
const second = 1000;

// Legacy timestamps may have more precision than a JavaScript Date.
function fractionOf(instant: string): string {
  const digits = instant.match(/\.(\d+)/)?.[1];
  return digits && /[1-9]/.test(digits) ? digits : '';
}

function civil(instant: string | null | undefined) {
  const utc = instant ? parseTimestamp(instant) : NaN;
  if (!Number.isFinite(utc)) return { time: '', offset: '' };
  const offset = offsetAt(utc);
  if (!/^[+-]\d\d:\d\d$/.test(offset)) return { time: '', offset: '' };
  const [hours, minutes] = offset.slice(1).split(':').map(Number);
  const shift = (hours * 60 + minutes) * 60 * second * (offset.startsWith('-') ? -1 : 1);
  return { time: new Date(utc + shift).toISOString().slice(0, 19), offset };
}

function validityUnits(validity: number) {
  return {
    days: Math.floor(validity / day),
    hours: Math.floor(validity / 3600) % 24,
    minutes: Math.floor(validity / 60) % 60,
    seconds: validity % 60,
  };
}

function validitySeconds({ days, hours, minutes, seconds }: ScheduleDraft): number {
  return days * day + hours * 3600 + minutes * 60 + seconds;
}

/** Refresh only an untouched relative window, preserving all other scheduling choices. */
export function seedValidity(draft: ScheduleDraft, seconds: number): ScheduleDraft {
  // A fixed deadline stays authoritative. Keep the hidden relative option current
  // too, in case the organizer switches back after reviewing a settings change.
  if (draft.defaultValiditySeconds === null ||
    draft.defaultValiditySeconds !== validitySeconds(draft) || draft.defaultValiditySeconds === seconds) {
    return draft;
  }
  return { ...draft, ...validityUnits(seconds), defaultValiditySeconds: seconds };
}

/** Convert saved instants to Brussels local dates, retaining the correct occurrence of a repeated hour.
 * Creation supplies zero until the defaults arrive. Keep the existing fallback for other callers. */
export function scheduleDraft(current?: StaffSchedule | null, defaultValiditySeconds = 7 * day): ScheduleDraft {
  const opening = civil(current?.opensAtUtc);
  // A legacy deadline must not get shorter when first edited at whole-second precision.
  const cutoff = current?.startBeforeUtc;
  const deadline = civil(cutoff && Number.isFinite(parseTimestamp(cutoff)) && fractionOf(cutoff)
    ? new Date((Math.floor(parseTimestamp(cutoff) / second) + 1) * second).toISOString()
    : cutoff);
  const invitation = civil(current?.invitationAtUtc);
  return {
    mode: current?.mode ?? 'DISABLED',
    immediate: !current,
    fixed: !!current && current.validitySeconds == null,
    opensAt: opening.time,
    opensAtOffset: opening.offset,
    startBefore: deadline.time,
    startBeforeOffset: deadline.offset,
    invitationAt: invitation.time,
    invitationAtOffset: invitation.offset,
    ...validityUnits(current?.validitySeconds ?? defaultValiditySeconds),
    defaultValiditySeconds: current ? null : defaultValiditySeconds,
  };
}

export function isTimedInvitation(mode: ScheduleDraft['mode']): boolean {
  return mode === 'AT_OPENING' || mode === 'SCHEDULED';
}

export function requiresExplicitOpening(draft: ScheduleDraft): boolean {
  return !!draft.requireTimedOpening && isTimedInvitation(draft.mode);
}

/** Reuse invitation intent only. Even a previously resolved window starts with blank local dates. */
export function freshScheduleDraft(mode: ScheduleDraft['mode'], validitySeconds: number): ScheduleDraft {
  return {
    ...scheduleDraft(null, validitySeconds),
    mode,
    immediate: !isTimedInvitation(mode),
    requireTimedOpening: true,
  };
}

/** Render the offset at this instant, which can differ between opening and cutoff. */
export function formatScheduleTime(instant: string | null | undefined, locale: string): string {
  if (!instant) return '';
  const utc = parseTimestamp(instant);
  if (!Number.isFinite(utc)) return '';
  const display = new Intl.DateTimeFormat(locale || 'en', {
    timeZone: brusselsTimeZone, dateStyle: 'medium', timeStyle: 'medium', hourCycle: 'h23',
  });
  const fraction = fractionOf(instant);
  let local = display.format(utc);
  if (fraction) {
    const decimal = new Intl.NumberFormat(locale || 'en').formatToParts(0.1)
      .find(part => part.type === 'decimal')?.value ?? '.';
    local = display.formatToParts(utc)
      .map(part => part.type === 'second' ? part.value + decimal + fraction : part.value).join('');
  }
  return local + ' · ' + brusselsTimeZone + ' (UTC' + offsetAt(utc) + ')';
}

/** Use the same validation for the preview and the submitted GraphQL input.
 * The server resolves immediate opening on confirmation, never from this local estimate. */
export function schedulePreview(draft: ScheduleDraft, currentOpening?: string | null, now = Date.now()) {
  const errors: ScheduleError[] = [];
  const offsets: Record<ScheduleTimeField, string[]> = { opensAt: [], startBefore: [], invitationAt: [] };

  function resolve(field: ScheduleTimeField): string | undefined {
    const value = draft[field];
    const wall = value.length === 16 ? value + ':00' : value;
    const naive = Date.parse(wall + 'Z');
    if (!Number.isFinite(naive) || new Date(naive).toISOString().slice(0, 19) !== wall) {
      errors.push({ field, reason: 'date' });
      return;
    }
    const choices = offsetsFor(wall);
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
  if (requiresExplicitOpening(draft) && draft.immediate) {
    errors.push({ field: 'opensAt', reason: 'date' });
  }
  const opensAt = draft.immediate ? undefined : resolve('opensAt');
  const chosen = draft.immediate ? clock : Date.parse(opensAt ?? '');
  const retained = opensAt && currentOpening && chosen === Math.floor(parseTimestamp(currentOpening) / second) * second;
  const fraction = retained ? fractionOf(currentOpening) : '';
  const opening = fraction ? chosen + second : chosen;
  if (opening < clock && !retained) {
    errors.push({ field: 'opensAt', reason: requiresExplicitOpening(draft) ? 'future' : 'past' });
  }
  const invitationAt = draft.mode === 'SCHEDULED' ? resolve('invitationAt') : undefined;
  if (invitationAt && Date.parse(invitationAt) > opening) {
    errors.push({ field: 'invitationAt', reason: 'late' });
  }

  const startBefore = draft.fixed ? resolve('startBefore') : undefined;
  const { days, hours, minutes, seconds } = draft;
  const validity = validitySeconds(draft);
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
    timeZoneId: brusselsTimeZone,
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

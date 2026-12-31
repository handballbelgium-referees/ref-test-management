/** All user-facing times use Brussels, regardless of the device or a legacy exam's zone. */
export const brusselsTimeZone = 'Europe/Brussels';

/** Treat ISO timestamps without an offset as UTC, like the stored application timestamps. */
export function parseTimestamp(value: string): number {
  const withoutOffset = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?$/.test(value);
  return Date.parse(withoutOffset ? value + 'Z' : value);
}

const zone = new Intl.DateTimeFormat('en-US', { timeZone: brusselsTimeZone, timeZoneName: 'longOffset' });

export function offsetAt(instant: number): string {
  const name = zone.formatToParts(instant).find(part => part.type === 'timeZoneName')?.value;
  return name === 'GMT' ? '+00:00' : name?.replace(/^GMT/, '') ?? '';
}

/** Check both sides of a transition, then verify every candidate at its actual instant.
 * A missing hour has no valid offset. A repeated hour must never default to either side. */
export function offsetsFor(wall: string): string[] {
  const naive = Date.parse(wall + 'Z');
  const offsets = [-1, 0, 1].map(delta => offsetAt(naive + delta * 86_400_000));
  return [...new Set(offsets)].filter(offset => {
    const instant = Date.parse(wall + offset);
    return Number.isFinite(instant) && offsetAt(instant) === offset;
  });
}

// The picker emits local midnight as an ISO instant. Read its calendar fields on
// the device before resolving the same calendar day in Brussels.
function brusselsMidnight(value: string, nextDay: boolean): string | undefined {
  const local = new Date(/^\d{4}-\d{2}-\d{2}$/.test(value) ? value + 'T12:00' : value);
  if (!Number.isFinite(local.getTime())) return undefined;

  const calendar = new Date(0);
  calendar.setUTCFullYear(local.getFullYear(), local.getMonth(), local.getDate() + (nextDay ? 1 : 0));
  if (!Number.isFinite(calendar.getTime())) return undefined;
  const wall = calendar.toISOString().split('T')[0] + 'T00:00:00';
  const [offset] = offsetsFor(wall);
  return offset ? new Date(wall + offset).toISOString() : undefined;
}

/** Include the entire final Brussels day, even when it lasts 23 or 25 hours. */
export function brusselsDateRange(after?: string, before?: string) {
  const gte = after ? brusselsMidnight(after, false) : undefined;
  const lt = before ? brusselsMidnight(before, true) : undefined;
  if (!gte && !lt) return undefined;
  return { ...(gte && { gte }), ...(lt && { lt }) };
}

const calendarDate = new Intl.DateTimeFormat('en-CA', {
  timeZone: brusselsTimeZone, year: 'numeric', month: '2-digit', day: '2-digit',
});

/** Calendar controls use local Date fields to carry a day, independently of the represented instant. */
export function brusselsToday(): Date {
  const parts = calendarDate.formatToParts(Date.now());
  const field = (type: 'year' | 'month' | 'day') => Number(parts.find(part => part.type === type)?.value);
  return new Date(field('year'), field('month') - 1, field('day'));
}

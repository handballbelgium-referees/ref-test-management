export const MAX_TEST_MINUTES = 24 * 60;

export function durationError(minutes: number) {
  return Number.isInteger(minutes) && minutes >= 1 && minutes <= MAX_TEST_MINUTES
    ? null
    : { kind: 'duration', message: 'duration_limit' };
}

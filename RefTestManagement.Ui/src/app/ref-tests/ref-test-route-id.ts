/** Only the URL-safe RefTest node IDs emitted by the list and audit log can open detail. */
export function refTestRouteId(value: string | null): string | null {
  if (!value || !/^[A-Za-z0-9_-]{32}$/.test(value)) return null;
  const bytes = atob(value.replace(/-/g, '+').replace(/_/g, '/'));
  return bytes.startsWith('RefTest:') ? value : null;
}

const legacy = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i;
const current = /^[A-Za-z0-9_-]{32}$/;

/** The API formats a RefTest node as the type prefix and Guid.ToByteArray(), in URL-safe base64. */
export function refTestRouteId(value: string | null): string | null {
  if (!value) return null;
  if (current.test(value)) {
    const bytes = atob(value.replace(/-/g, '+').replace(/_/g, '/'));
    return bytes.startsWith('RefTest:') ? value : null;
  }
  if (!legacy.test(value)) return null;

  // Guid.ToByteArray stores the first three groups little-endian. The last eight bytes stay in order.
  const bytes = value.replaceAll('-', '').match(/../g)!.map(pair => Number.parseInt(pair, 16));
  const order = [3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15];
  return btoa('RefTest:' + String.fromCharCode(...order.map(index => bytes[index])))
    .replace(/\+/g, '-').replace(/\//g, '_');
}

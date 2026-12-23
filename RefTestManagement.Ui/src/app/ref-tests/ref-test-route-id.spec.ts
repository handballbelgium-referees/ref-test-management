import { expect, it } from 'vitest';
import { refTestRouteId } from './ref-test-route-id';

// RefTestRouteIdentityTests checks these values against the application schema.
it.each([
  ['00112233-4455-6677-8899-aabbccddeeff', 'UmVmVGVzdDozIhEAVUR3ZoiZqrvM3e7_'],
  ['a4d11111-2222-3333-4444-555555555555', 'UmVmVGVzdDoREdGkIiIzM0REVVVVVVVV'],
  ['fbfbfbfb-fbfb-fbfb-fbfb-fbfbfbfbfbfb', 'UmVmVGVzdDr7-_v7-_v7-_v7-_v7-_v7'],
])('accepts the application ID and rejects the raw GUID %s', (legacy, current) => {
  expect(refTestRouteId(legacy)).toBeNull();
  expect(refTestRouteId(legacy.toUpperCase())).toBeNull();
  expect(refTestRouteId(current)).toBe(current);
});

it.each([null, '', 'not-an-id', '0'.repeat(32), 'UmVmVGVzdDozIhEAVUR3ZoiZqrvM3e7/',
  '00112233-4455-6677-8899-aabbccddeefg', btoa('Another:' + '0'.repeat(16))])(
  'rejects malformed or unrelated route ID %s', value => expect(refTestRouteId(value)).toBeNull());

import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import { RecoveryDestination } from './recovery-destination';

describe('temporary protected navigation', () => {
  const id = 'a4d11111-2222-3333-4444-555555555555';
  // Same synthetic record as RefTestAndAuditLinksUseTheSameUrlSafeNodeId.
  const node = 'UmVmVGVzdDr7-_v7-_v7-_v7-_v7-_v7';
  it.each(['/ref-tests/' + node, '/ref-tests/' + node + '/details', '/ref-tests/' + node + '/questions',
    '/ref-tests', '/ref-tests/create', '/audit-logs'])(
    'keeps only the internal path and consumes %s once', path => {
      TestBed.configureTestingModule({ providers: [provideRouter([])] });
      const recovery = TestBed.inject(RecoveryDestination);
      const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
      recovery.remember(path + '?query=discard#fragment');
      recovery.resume();
      recovery.resume();
      expect(navigate).toHaveBeenCalledTimes(1);
      expect(navigate.mock.calls[0][0].toString()).toBe(path);
      expect(recovery.destination()).toBeNull();
    });

  it.each(['/ref-tests/' + id, '/ref-tests/' + id + '/questions', '/ref-tests/' + id + '/details',
    '/ref-tests/' + node.toLowerCase(), '/ref-tests/' + node + '=',
    '/ref-tests/' + node.slice(1), '/ref-tests/' + node + '/other', '/ref-tests/' + 'a'.repeat(32),
    '/ref-tests/' + node.replace('-', '+'), '/ref-tests/' + node.replace('_', '/'),
    '//other.invalid', 'https://other.invalid/', '/ref-tests/%2f', '/ref-tests/invalid',
    '/privacy/withdrawal-confirmation', '/ref-test/take', '/ref-tests;key=discard', '/ref-tests(aux:out)'])(
    'drops %s', path => {
      const recovery = TestBed.inject(RecoveryDestination);
      recovery.remember(path);
      expect(recovery.destination()).toBeNull();
    });
});

it('consumes only a fresh matching tab return and clears canceled or superseded attempts', () => {
  TestBed.configureTestingModule({ providers: [provideRouter([])] });
  const recovery = TestBed.inject(RecoveryDestination);
  const win = window;
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: true })));
  const proofs = { reference: 'fixture', cancellation: 'cancel-fixture' };
  try {
    expect(recovery.prepareReturn(win, '/ref-tests')).toBe('/');
    expect(recovery.prepareReturn(win, '/privacy', proofs)).toBe('/');
    const path = recovery.prepareReturn(win, '/ref-tests?private#fragment', proofs);
    win.history.replaceState(null, '', path);
    const first = recovery.takeReturn(win);
    expect(first).toMatchObject({ path: '/ref-tests', target: 'list', evidence: 'fixture' });
    expect(first?.current()).toBe(true);
    expect(recovery.takeReturn(win)).toBeUndefined();
    const newer = recovery.prepareReturn(win, '/audit-logs', proofs);
    expect(first?.current()).toBe(false);
    expect(recovery.takeReturn(win)).toBeUndefined();
    win.history.replaceState(null, '', newer);
    expect(recovery.takeReturn(win)).toMatchObject({ path: '/audit-logs', target: 'audit', evidence: 'fixture' });
    expect(recovery.takeReturn(win)).toBeUndefined();
    const existing = recovery.prepareReturn(win, '/ref-tests', proofs);
    const stored = JSON.parse(win.sessionStorage.getItem('organizer-return')!);
    stored.path = '/ref-tests/00112233-4455-6677-8899-aabbccddeeff/questions';
    win.sessionStorage.setItem('organizer-return', JSON.stringify(stored));
    win.history.replaceState(null, '', existing);
    expect(recovery.takeReturn(win)).toBeUndefined();
    const canceled = recovery.prepareReturn(win, '/ref-tests', proofs);
    win.history.replaceState(null, '', canceled);
    recovery.cancelReturn(win);
    expect(recovery.takeReturn(win)).toBeUndefined();
  } finally {
    win.history.replaceState(null, '', '/');
    vi.unstubAllGlobals();
  }
});

it('T91-01 captures proof and cancels an attempt when its copy returns to neutral Home', () => {
  const cancel = vi.fn(() => Promise.resolve({ ok: true }));
  vi.stubGlobal('fetch', cancel);
  TestBed.configureTestingModule({ providers: [provideRouter([])] });
  const recovery = TestBed.inject(RecoveryDestination);
  try {
    recovery.prepareReturn(window, '/ref-tests', { reference: 'one', cancellation: 'cancel-one' });
    window.history.replaceState(null, '', '/');
    expect(recovery.takeReturn(window)).toBeUndefined();
    expect(recovery.takeReturn(window)).toBeUndefined();
    expect(cancel).toHaveBeenCalledExactlyOnceWith('/Account/CancelReturn', expect.objectContaining({
      headers: { 'X-Organizer-Return-Protocol': '3', 'X-Organizer-Cancellation': 'cancel-one' },
      keepalive: true,
      mode: 'same-origin',
      redirect: 'error',
    }));
  } finally {
    recovery.cancelReturn(window);
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
  }
});

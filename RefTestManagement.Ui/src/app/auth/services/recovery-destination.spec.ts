import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import { RecoveryDestination } from './recovery-destination';

describe('temporary protected navigation', () => {
  const id = 'a4d11111-2222-3333-4444-555555555555';
  it.each(['/ref-tests', '/ref-tests/create', '/audit-logs', '/ref-tests/' + id,
    '/ref-tests/' + id + '/questions', '/ref-tests/' + id + '/details'])(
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

  it.each(['//other.invalid', 'https://other.invalid/', '/ref-tests/%2f', '/ref-tests/invalid',
    '/privacy/withdrawal-confirmation', '/ref-test/take', '/ref-tests;key=discard', '/ref-tests(aux:out)'])(
    'drops %s', path => {
      const recovery = TestBed.inject(RecoveryDestination);
      recovery.remember(path);
      expect(recovery.destination()).toBeNull();
    });
});

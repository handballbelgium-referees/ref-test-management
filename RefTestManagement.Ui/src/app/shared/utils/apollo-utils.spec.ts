import { DestroyRef } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, Subject, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { StaffRequestInterrupted } from '../../auth/services/staff-transport';
import { runMutation } from './apollo-utils';

describe('staff mutation callbacks', () => {
  it('releases loading on a suspension without running any obsolete dialog handler', () => {
    const onComplete = vi.fn();
    const onError = vi.fn();
    const onSuccess = vi.fn();
    const source = new Subject<{ loading: boolean; data: undefined }>();
    const state = runMutation(source, TestBed.inject(DestroyRef), { onComplete, onError, onSuccess });
    source.next({ loading: true, data: undefined });
    expect(state.loading()).toBe(true);
    source.error(new StaffRequestInterrupted());
    expect(state.loading()).toBe(false);
    expect(state.success()).toBe(false);
    expect(onComplete).not.toHaveBeenCalled();
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();
  });

  it('retains the original callbacks for ordinary success and failure', () => {
    const onComplete = vi.fn();
    const onError = vi.fn();
    const onSuccess = vi.fn();
    const callbacks = { onComplete, onError, onSuccess };
    runMutation(of({ data: { ok: true } }), TestBed.inject(DestroyRef), callbacks);
    runMutation(throwError(() => new Error('Rejected')), TestBed.inject(DestroyRef), callbacks);
    expect(onComplete).toHaveBeenCalledTimes(2);
    expect(onSuccess).toHaveBeenCalledOnce();
    expect(onError).toHaveBeenCalledOnce();
  });
});

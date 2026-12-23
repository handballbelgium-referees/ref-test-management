import { Injector, runInInjectionContext, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createDialogOperation } from './dialog-utils';

describe('createDialogOperation', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('does not invoke a confirmation callback more than once while it is in flight', () => {
    TestBed.configureTestingModule({});
    const callback = vi.fn(() => ({
      loading: signal(false).asReadonly(),
      success: signal(false).asReadonly(),
      error: signal<unknown>(null).asReadonly(),
    }));
    const operation = runInInjectionContext(TestBed.inject(Injector), () =>
      createDialogOperation(callback, () => ['selected-ref-test']),
    );

    operation.confirm(undefined);
    operation.confirm(undefined);

    expect(callback).toHaveBeenCalledTimes(1);
  });

  it.each([true, false])('keeps a later opening isolated after completion (%s)', succeeds => {
    TestBed.configureTestingModule({});
    const pending = signal(true);
    const success = signal(false);
    const error = signal<unknown>(null);
    const callback = vi.fn(() => ({ loading: pending, success, error }));
    const operation = runInInjectionContext(TestBed.inject(Injector), () =>
      createDialogOperation<void, string>(callback),
    );
    operation.initiate('first');
    operation.confirm(undefined);
    TestBed.tick();
    expect(operation.loading()).toBe(true);
    operation.cancel();
    operation.initiate('second');
    operation.cancel();
    operation.initiate('third');
    operation.confirm(undefined);
    expect(callback).toHaveBeenCalledTimes(1);
    expect(operation.loading()).toBe(false);
    success.set(succeeds);
    if (!succeeds) error.set(new Error());
    pending.set(false);
    TestBed.tick();
    expect(operation.show()).toBe(true);
    expect(operation.initialData()).toBe('third');
    operation.confirm(undefined);
    TestBed.tick();
    expect(callback).toHaveBeenCalledTimes(2);
    expect(operation.show()).toBe(!succeeds);
  });
});

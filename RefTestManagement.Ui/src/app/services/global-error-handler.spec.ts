import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { ErrorReporter } from './error-reporter';
import { GlobalErrorHandler } from './global-error-handler';

function setup() {
  const report = vi.fn();
  TestBed.configureTestingModule({
    providers: [GlobalErrorHandler, { provide: ErrorReporter, useValue: { report } }],
  });
  return { handler: TestBed.inject(GlobalErrorHandler), report };
}

describe('GlobalErrorHandler', () => {
  it('suppresses direct and wrapped ResizeObserver notifications only', () => {
    const { handler, report } = setup();
    const message = 'ResizeObserver loop completed with undelivered notifications.';
    handler.handleError(new Error(message));
    handler.handleError({ cause: { type: 'error', message } });
    expect(report).not.toHaveBeenCalled();

    handler.handleError({ cause: { type: 'other', message } });
    handler.handleError({ message: 'unrelated error' });
    expect(report.mock.calls).toEqual([['CLIENT_UNHANDLED'], ['CLIENT_UNHANDLED']]);
  });

  it('reports once without passing on primitives, cycles, proxy traps or throwing properties', () => {
    const { handler, report } = setup();
    const marker = 'Rtm938Sentinel';
    const fail = (): never => {
      throw new Error(marker);
    };
    const circular: { cause?: unknown } = {};
    circular.cause = circular;
    const coerce = vi.fn(fail);
    const failures = [
      undefined, null, false, 1, Symbol(marker), marker, circular,
      { message: { includes: coerce, toString: coerce } },
      { get message() { return fail(); } },
      { get cause() { return fail(); } },
      { cause: { type: 'error', get message() { return fail(); } } },
      new Proxy({}, { has: fail }),
      new Proxy({ message: marker }, { get: fail }),
      { errors: [{ extensions: { response: { headers: marker } } }], stack: marker },
    ];
    for (const failure of failures) handler.handleError(failure);

    expect(coerce).not.toHaveBeenCalled();
    expect(report.mock.calls).toEqual(failures.map(() => ['CLIENT_UNHANDLED']));
  });

  it('does not feed a reporting callback failure back into the handler', () => {
    const { handler, report } = setup();
    report.mockImplementation(() => {
      throw new Error('failed callback');
    });
    handler.handleError(new Error('synthetic'));
    expect(report.mock.calls).toEqual([['CLIENT_UNHANDLED']]);
  });
});

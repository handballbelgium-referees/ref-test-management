import { afterEach, describe, expect, it, vi } from 'vitest';
import { ErrorReporter, reportBootstrapFailure } from './error-reporter';

describe('ErrorReporter', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('discards the entire rejection before dependency injection', async () => {
    const sink = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const read = vi.fn(() => {
      throw new Error('inaccessible');
    });
    const rejection = new Proxy({}, { get: read, getPrototypeOf: read });
    await Promise.reject(rejection).catch(reportBootstrapFailure);

    expect(read).not.toHaveBeenCalled();
    expect(sink.mock.calls).toEqual([['CLIENT_BOOTSTRAP']]);
  });

  it('accepts only the fixed signal and drops extra arguments and untrusted contexts', () => {
    const sink = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const reporter = new ErrorReporter();
    const marker = 'Rtm938Sentinel';
    const failure = {
      name: marker,
      cause: { body: marker, errors: [{ extensions: { variables: marker } }] },
      stack: marker,
    };
    const read = vi.fn(() => {
      throw new Error(marker);
    });
    const hostile = new Proxy(failure, { get: read, getPrototypeOf: read });
    const contexts = [
      null, undefined, 'CLIENT_BOOTSTRAP', 'CLIENT_STREAM\n', 'CLIENT_OPERATION ' + marker,
      'graphql:' + marker, marker, hostile, Symbol(marker),
    ];
    for (const context of contexts) {
      Reflect.apply(reporter.report, reporter, [context, hostile]);
    }
    for (const code of ['CLIENT_OPERATION', 'CLIENT_STREAM', 'CLIENT_UNHANDLED'] as const) {
      Reflect.apply(reporter.report, reporter, [code, failure]);
    }

    expect(read).not.toHaveBeenCalled();
    expect(sink.mock.calls).toEqual([
      ...contexts.map(() => ['CLIENT_UNHANDLED']),
      ['CLIENT_OPERATION'],
      ['CLIENT_STREAM'],
      ['CLIENT_UNHANDLED'],
    ]);
  });

  it('does not rethrow or retry if the console fails', async () => {
    const sink = vi.spyOn(console, 'error').mockImplementation(() => {
      throw new Error('unavailable');
    });
    await Promise.reject(null).catch(reportBootstrapFailure);
    new ErrorReporter().report('CLIENT_OPERATION');

    expect(sink.mock.calls).toEqual([['CLIENT_BOOTSTRAP'], ['CLIENT_OPERATION']]);
  });
});

import { ErrorHandler, inject, Service } from '@angular/core';
import { ErrorReporter } from './error-reporter';

// Browser errors can arrive directly or as the cause of an Angular error.
// Only inspect the fields needed to suppress this harmless browser notification.
function isResizeObserverLoop(error: unknown): boolean {
  const matches = (value: unknown) =>
    typeof value === 'string' && value.includes('ResizeObserver loop');

  try {
    if (typeof error !== 'object' || error === null) return false;
    if ('message' in error && matches(error.message)) return true;

    const cause = 'cause' in error ? error.cause : null;
    return (
      typeof cause === 'object' &&
      cause !== null &&
      'type' in cause &&
      cause.type === 'error' &&
      'message' in cause &&
      matches(cause.message)
    );
  } catch {
    // Untrusted objects can throw even on a property check.
    return false;
  }
}

@Service({ autoProvided: false })
export class GlobalErrorHandler implements ErrorHandler {
  private readonly _reporter = inject(ErrorReporter);

  handleError(error: unknown): void {
    if (isResizeObserverLoop(error)) return;

    try {
      this._reporter.report('CLIENT_UNHANDLED');
    } catch {
      // Reporting is the last boundary. Never send a callback failure back through it.
    }
  }
}

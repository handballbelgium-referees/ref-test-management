import { Service } from '@angular/core';

type ClientDiagnostic = 'CLIENT_UNHANDLED' | 'CLIENT_OPERATION' | 'CLIENT_STREAM';

// Keep the same boundary in every build. Even the failure of a callback during
// startup can contain a document, credentials or a participant's details.
function emit(code: ClientDiagnostic | 'CLIENT_BOOTSTRAP'): void {
  try {
    console.error(code);
  } catch {
    // A disabled or failing console must not become another unhandled rejection.
  }
}

/** Can run before an injector exists. Discard the rejection without inspecting it. */
export function reportBootstrapFailure(): void {
  emit('CLIENT_BOOTSTRAP');
}

@Service()
export class ErrorReporter {
  report(code: ClientDiagnostic): void {
    // Keep the runtime check even for typed callers. Context and error objects
    // are never formatted, including when a caller supplies an unexpected type.
    emit(code === 'CLIENT_OPERATION' || code === 'CLIENT_STREAM' ? code : 'CLIENT_UNHANDLED');
  }
}

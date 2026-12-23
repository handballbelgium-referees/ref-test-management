import { DestroyRef, inject, Service, signal } from '@angular/core';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { Apollo } from 'apollo-angular';
import { defer, Observable, Subject } from 'rxjs';
import { MutationCallbacks, runMutation } from '../../../shared/utils/apollo-utils';

type Hold = { phase: 'saving' | 'unknown' | 'refreshing'; revision: string };

/** Reset by OrganizerSession when the account or its access changes. A detail route owns its dialog, never the lifetime of a write. */
@Service()
export class PendingDetailEdits {
  private readonly lifetime = inject(DestroyRef);
  private readonly holds = signal(new Map<string, Hold>());
  private readonly outcomes = new Subject<string>();
  readonly settled = this.outcomes.asObservable();

  reset() {
    this.holds.set(new Map());
  }

  current(id: string) {
    return this.holds().get(id);
  }

  private set(id: string, hold?: Hold) {
    this.holds.update(previous => {
      const next = new Map(previous);
      if (hold) next.set(id, hold);
      else next.delete(id);
      return next;
    });
  }

  /** Only a watch started after this exact outcome may clear the hold. */
  reconcile(id: string, snapshot: Hold | undefined, revision: string) {
    if (!snapshot || snapshot.phase === 'saving' || this.current(id) !== snapshot || !revision) return;
    // A changed revision supersedes the old conditional write, even if its response was lost.
    // It does not imply success. The editor must still reconcile the user's changes.
    if (snapshot.phase === 'unknown' && snapshot.revision === revision) return;
    this.set(id);
  }

  run<T>(id: string, revision: string, request: () => Observable<Apollo.MutateResult<T>>,
         accepted: (result: Apollo.MutateResult<T>) => boolean, callbacks: MutationCallbacks<void>) {
    if (this.lifetime.destroyed || !id || !revision || this.current(id)) return;
    const claim: Hold = { phase: 'saving', revision };
    this.set(id, claim);
    let known = false;
    return runMutation<T, void>(defer(request), this.lifetime, {
      ...callbacks,
      onSuccess: () => {
        if (this.current(id) !== claim) return;
        known = true;
        callbacks.onSuccess?.();
      },
      onError: error => {
        if (this.current(id) !== claim) return;
        known = CombinedGraphQLErrors.is(error) && error.errors.some(issue =>
          ['CONCURRENT_MODIFICATION', 'INVALID_DURATION', 'AMBIGUOUS_TITLE'].includes(String(issue.extensions?.['code'])));
        callbacks.onError?.(error);
      },
      onComplete: () => {
        if (this.lifetime.destroyed || this.current(id) !== claim) return;
        this.set(id, { phase: known ? 'refreshing' : 'unknown', revision });
        this.outcomes.next(id);
        callbacks.onComplete?.();
      },
    }, result => {
      if (!accepted(result)) throw new Error('Unconfirmed edit');
    });
  }
}

import { effect, signal, untracked } from '@angular/core';
import { Observable, take } from 'rxjs';
import type { GetRefTestByIdQuery } from '../../../../../graphql/generated';

export type EditSnapshot = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

export function reconcile<T>(base: T, draft: T, latest: T, equal: (a: T, b: T) => boolean = Object.is) {
  const dirty = !equal(base, draft);
  return {
    value: dirty ? draft : latest,
    conflict: dirty && !equal(base, latest) && !equal(draft, latest),
  };
}

/** Advance a draft only after every group has reconciled. Closing the editor discards its baseline. */
export function editBaseline(
  source: () => EditSnapshot | undefined,
  merge: (current: EditSnapshot, previous?: EditSnapshot) => boolean | Observable<boolean>,
) {
  const baseline = signal<EditSnapshot | undefined>(undefined);
  const conflict = signal(false);
  effect(onCleanup => {
    const current = source();
    untracked(() => {
      if (!current) {
        baseline.set(undefined);
        conflict.set(false);
        return;
      }
      const previous = baseline();
      if (conflict() || (previous && previous.id !== current.id)) {
        conflict.set(true);
        return;
      }
      const result = merge(current, previous);
      const finish = (accepted: boolean) => {
        if (source() !== current) return;
        if (accepted) baseline.set(current);
        else conflict.set(true);
      };
      if (typeof result === 'boolean') finish(result);
      else {
        // Keep the old baseline until a single decision for this snapshot arrives.
        const check = result.pipe(take(1)).subscribe({ next: finish, error: () => finish(false) });
        onCleanup(() => check.unsubscribe());
      }
    });
  });
  function reload() {
    const current = source();
    if (current && current.id === baseline()?.id && merge(current) === true) {
      baseline.set(current);
      conflict.set(false);
    }
  }
  return { baseline: baseline.asReadonly(), conflict: conflict.asReadonly(), reload };
}

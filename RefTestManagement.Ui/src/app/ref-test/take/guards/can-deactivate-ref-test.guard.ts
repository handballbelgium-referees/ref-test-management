import { CanDeactivateFn } from '@angular/router';
import { TakeRefTest } from '../take-ref-test';

/**
 * Asks the participant to confirm before they navigate away from an assessment in progress.
 *
 * The confirmation is delegated to the component, which resolves it through the app's own
 * translated dialog. This guard previously called the browser's `confirm()` with an English
 * string, which meant Dutch, French and German participants were interrupted mid-assessment by a
 * message they might not read — and it made `LeaveRefTestDialog` unreachable, because nothing else
 * ever opened it.
 */
export const refTestGuard: CanDeactivateFn<TakeRefTest> = (component) => {
  // The routed component owns the store for this attempt.
  const store = component.store;
  if (store.completed() || store.withdrawalQueued()) return true;
  // A refused start returns to welcome with nothing to save. Keep the dialog for a live attempt.
  if (store.startRefused() && !store.startTime() && store.questions().length === 0) return true;
  return component.canDeactivate();
};

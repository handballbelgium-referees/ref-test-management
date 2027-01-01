import { DestroyRef, inject, Injectable } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { filter, firstValueFrom, Observable } from 'rxjs';
import {
  ApplyMailboxReviewGQL, MailboxInterruptionKind, MailboxReviewAction, PreviewMailboxReviewGQL,
} from '../../../graphql/generated';

const refusals = [
  'INVALID_INPUT', 'NOT_AVAILABLE', 'FORBIDDEN', 'INVALID_PREVIEW', 'REVIEW_UNAVAILABLE',
] as const;
export type MailboxReviewError = typeof refusals[number] | 'UNKNOWN_OUTCOME';
export interface MailboxReviewPreview {
  availableActions: MailboxReviewAction[];
  raisedAtUtc?: string | null;
  reviewDueAtUtc?: string | null;
  interruption?: MailboxInterruptionKind | null;
  receivedAtUtc?: string | null;
  confirmation?: string | null;
  errorCode?: MailboxReviewError | null;
}

function forbidden(error: unknown): boolean {
  return CombinedGraphQLErrors.is(error) &&
    error.errors.some(e => String(e.extensions?.['code']).startsWith('AUTH_'));
}

/** One screen lifetime. Do not retain response objects or log transport failures. */
@Injectable()
export class MailboxReviewData {
  private readonly lookup = inject(PreviewMailboxReviewGQL);
  private readonly decision = inject(ApplyMailboxReviewGQL);
  private readonly destroyRef = inject(DestroyRef);
  private readonly controller = new AbortController();
  private readonly options = {
    fetchPolicy: 'no-cache', errorPolicy: 'none',
    context: { queryDeduplication: false, privateSignal: this.controller.signal },
  } as const;

  constructor() {
    this.destroyRef.onDestroy(() => this.controller.abort());
  }

  async preview(email: string, action: MailboxReviewAction): Promise<MailboxReviewPreview> {
    try {
      const data = await this.receive(this.lookup.mutate({ ...this.options, variables: { input: { email, action } } }));
      const value = data?.previewMailboxReview;
      const errorCode = refusals.find(code => code === value?.errorCode);
      if (errorCode && errorCode !== 'NOT_AVAILABLE') return { availableActions: [], errorCode };
      if (value && Array.isArray(value.availableActions) && (errorCode === 'NOT_AVAILABLE' ||
          (value.errorCode === null && value.confirmation && value.availableActions.includes(action)))) {
        const { availableActions, raisedAtUtc, reviewDueAtUtc, interruption, receivedAtUtc } = value;
        return { availableActions, raisedAtUtc, reviewDueAtUtc, interruption, receivedAtUtc,
          confirmation: errorCode ? null : value.confirmation, errorCode: errorCode ?? null };
      }
    } catch (error) {
      if (forbidden(error)) return { availableActions: [], errorCode: 'FORBIDDEN' };
    }
    return { availableActions: [], errorCode: 'REVIEW_UNAVAILABLE' };
  }

  async apply(email: string, action: MailboxReviewAction, confirmation: string,
    privatelyRecorded: boolean, ambiguityResolved: boolean): Promise<MailboxReviewError | null> {
    try {
      const input = { email, action, confirmation, privatelyRecorded, ambiguityResolved };
      const data = await this.receive(this.decision.mutate({ ...this.options, variables: { input } }));
      const errorCode = data?.applyMailboxReview?.errorCode;
      if (errorCode === null) return null;
      return refusals.find(code => code === errorCode) ?? 'UNKNOWN_OUTCOME';
    } catch (error) {
      // Even if the response was lost, the transaction may have committed.
      return forbidden(error) ? 'FORBIDDEN' : 'UNKNOWN_OUTCOME';
    }
  }

  private async receive<T>(operation: Observable<{ data?: T | null; error?: unknown; loading?: boolean }>) {
    const reply = await firstValueFrom(operation.pipe(
      filter(response => !response.loading), takeUntilDestroyed(this.destroyRef),
    ));
    if (reply.error) throw reply.error;
    return reply.data;
  }
}

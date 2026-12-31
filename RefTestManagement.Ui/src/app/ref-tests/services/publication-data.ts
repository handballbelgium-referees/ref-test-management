import { inject, Service } from '@angular/core';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { catchError, filter, map, Observable, take, throwError, throwIfEmpty } from 'rxjs';
import {
  PreviewExamSessionPublicationGQL, PreviewRefTestPublicationGQL, PreviewRefTestPublicationQuery,
  PublishExamSessionResultsGQL, PublishRefTestResultsGQL, PublishRefTestResultsMutation, ReleaseAction,
} from '../../../../graphql/generated';

export interface PublicationScope {
  id: string;
  session: boolean;
  action: ReleaseAction;
}

export type PublicationPreview = PreviewRefTestPublicationQuery['previewRefTestPublication'];
type Receipt = NonNullable<PublishRefTestResultsMutation['publishRefTestResults']['publicationConfirmation']>;

export const publicationPageSize = 20;

// Only fixed codes leave this boundary. Apollo errors can contain the submitted variables.
function failure(error: unknown): Observable<never> {
  const codes = CombinedGraphQLErrors.is(error)
    ? error.errors.map(e => String(e.extensions?.['code'])) : [];
  const status = error && typeof error === 'object'
    ? 'statusCode' in error ? error.statusCode : 'status' in error ? error.status : null : null;
  if (status === 401 || status === 403 ||
      codes.some(code => code.startsWith('AUTH_') || code === 'REFTEST_PUBLICATION_FORBIDDEN')) {
    return throwError(() => new Error('denied'));
  }
  if (codes.some(code => code.startsWith('REFTEST_PUBLICATION_'))) {
    return throwError(() => new Error('stale'));
  }
  return throwError(() => new Error('failed'));
}

/** Neither active names nor a confirmation fingerprint may enter the normalized cache. */
@Service()
export class PublicationData {
  private readonly testPreview = inject(PreviewRefTestPublicationGQL);
  private readonly sessionPreview = inject(PreviewExamSessionPublicationGQL);
  private readonly testPublish = inject(PublishRefTestResultsGQL);
  private readonly sessionPublish = inject(PublishExamSessionResultsGQL);

  preview({ id, session, action }: PublicationScope, offset: number, fingerprint?: string): Observable<PublicationPreview> {
    const options = {
      variables: { id, action, first: publicationPageSize, offset, fingerprint },
      fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    } as const;
    const request = session
      ? this.sessionPreview.fetch(options).pipe(map(r => r.data?.previewExamSessionPublication))
      : this.testPreview.fetch(options).pipe(map(r => r.data?.previewRefTestPublication));
    return request.pipe(
      take(1), throwIfEmpty(), catchError(failure),
      map(page => {
        if (!page?.fingerprint || (fingerprint && page.fingerprint !== fingerprint)) {
          throw new Error('stale');
        }
        return page;
      }),
    );
  }

  publish({ id, session, action }: PublicationScope, fingerprint: string, requestId: string): Observable<Receipt> {
    const options = { variables: { input: { id, action, fingerprint, requestId } }, fetchPolicy: 'no-cache' } as const;
    const request = session
      ? this.sessionPublish.mutate(options).pipe(
          filter(r => !r.loading), map(r => r.data?.publishExamSessionResults?.publicationConfirmation))
      : this.testPublish.mutate(options).pipe(
          filter(r => !r.loading), map(r => r.data?.publishRefTestResults?.publicationConfirmation));
    return request.pipe(
      take(1), throwIfEmpty(), catchError(failure),
      map(receipt => {
        if (!receipt) throw new Error('failed');
        return receipt;
      }),
    );
  }
}

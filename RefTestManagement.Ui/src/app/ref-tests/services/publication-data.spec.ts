import { TestBed } from '@angular/core/testing';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { firstValueFrom, of, throwError } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  PreviewExamSessionPublicationGQL, PreviewRefTestPublicationGQL,
  PublishExamSessionResultsGQL, PublishRefTestResultsGQL,
} from '../../../../graphql/generated';
import { PublicationData } from './publication-data';
import { Permissions } from '../../auth/models/permissions';
import { PermissionsService } from '../../auth/services/permissions';

describe('PublicationData', () => {
  const scope = { id: 'target', session: false, action: 'SCORE' } as const;
  const previewTest = vi.fn();
  const previewSession = vi.fn();
  const publishTest = vi.fn();
  const publishSession = vi.fn();
  let data: PublicationData;
  const hasPermission = vi.fn<(grant: string) => boolean>();

  beforeEach(() => {
    vi.resetAllMocks();
    hasPermission.mockReturnValue(true);
    TestBed.configureTestingModule({
      providers: [
        { provide: PermissionsService, useValue: { hasPermission } },
        { provide: PreviewRefTestPublicationGQL, useValue: { fetch: previewTest } },
        { provide: PreviewExamSessionPublicationGQL, useValue: { fetch: previewSession } },
        { provide: PublishRefTestResultsGQL, useValue: { mutate: publishTest } },
        { provide: PublishExamSessionResultsGQL, useValue: { mutate: publishSession } },
      ],
    });
    data = TestBed.inject(PublicationData);
  });

  it('rejects direct review calls and an implicit review without the answer grant', async () => {
    hasPermission.mockImplementation(grant => grant !== Permissions.RefTests.ViewDetailQuestions);
    const review = { ...scope, action: 'REVIEW' } as const;
    await expect(firstValueFrom(data.preview(review, 0))).rejects.toThrow('denied');
    await expect(firstValueFrom(data.publish(review, 'review', 'request'))).rejects.toThrow('denied');
    expect(previewTest).not.toHaveBeenCalled();
    expect(publishTest).not.toHaveBeenCalled();
    previewSession.mockReturnValue(of({ data: { previewExamSessionPublication: { fingerprint: 'review', implicitReview: true } } }));
    await expect(firstValueFrom(data.preview({ ...scope, session: true }, 0))).rejects.toThrow('denied');
  });

  it('pages only within the reviewed cohort without caching identities or merging requests', async () => {
    const page = { fingerprint: 'review', totalCount: 21 };
    previewSession.mockReturnValueOnce(of({ data: { previewExamSessionPublication: page } }))
      .mockReturnValueOnce(of({ data: { previewExamSessionPublication: { fingerprint: 'new' } } }));
    const group = { ...scope, session: true };
    await expect(firstValueFrom(data.preview(group, 20, 'review'))).resolves.toEqual(page);
    expect(previewSession).toHaveBeenCalledWith({
      variables: { id: 'target', action: 'SCORE', offset: 20, first: 20, fingerprint: 'review' },
      fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    await expect(firstValueFrom(data.preview(group, 0, 'review'))).rejects.toThrow('stale');
    expect(previewTest).not.toHaveBeenCalled();
  });

  it.each([true, false])('waits for the receipt and submits only the original command, session %s', async session => {
    const receipt = { scoresReleased: 1, reviewsReleased: 1, notifications: 1, replayed: true, refreshFailed: false };
    const field = session ? 'publishExamSessionResults' : 'publishRefTestResults';
    const send = session ? publishSession : publishTest;
    send.mockReturnValue(of({ loading: true }, { data: { [field]: { publicationConfirmation: receipt } } }));
    await expect(firstValueFrom(data.publish({ ...scope, session }, 'review', 'request'))).resolves.toEqual(receipt);
    expect(send).toHaveBeenCalledWith({
      variables: { input: { id: 'target', action: 'SCORE', fingerprint: 'review', requestId: 'request' } },
      fetchPolicy: 'no-cache',
    });
    expect(session ? publishTest : publishSession).not.toHaveBeenCalled();
  });

  it.each([
    ['AUTH_NOT_AUTHORIZED', 'denied'], ['REFTEST_PUBLICATION_FORBIDDEN', 'denied'],
    ['REFTEST_PUBLICATION_STALE', 'stale'], ['REFTEST_PUBLICATION_CONFLICT', 'stale'],
    ['REFTEST_PUBLICATION_INVALID', 'stale'], ['OTHER', 'failed'],
  ])('sanitizes %s failures', async (code, expected) => {
    previewTest.mockReturnValue(throwError(() => new CombinedGraphQLErrors({
      errors: [{ message: 'Discard this message', extensions: { code } }],
    })));
    await expect(firstValueFrom(data.preview(scope, 0))).rejects.toEqual(new Error(expected));
  });

  it('treats a denied transport as loss of access and a missing receipt as uncertain', async () => {
    publishTest.mockReturnValueOnce(throwError(() => ({ statusCode: 403 })))
      .mockReturnValueOnce(of({ data: { publishRefTestResults: { publicationConfirmation: null } } }));
    await expect(firstValueFrom(data.publish(scope, 'review', 'request'))).rejects.toThrow('denied');
    await expect(firstValueFrom(data.publish(scope, 'review', 'request'))).rejects.toThrow('failed');
  });
});

import { TestBed } from '@angular/core/testing';
import { NEVER, of, throwError } from 'rxjs';
import { ApplyMailboxReviewGQL, PreviewMailboxReviewGQL } from '../../../graphql/generated';
import { MailboxReviewData } from './mailbox-review-data';

describe('MailboxReviewData', () => {
  const lookup = vi.fn();
  const decision = vi.fn();
  const address = 'synthetic@example.invalid';
  let data: MailboxReviewData;

  beforeEach(() => {
    lookup.mockReset();
    decision.mockReset();
    TestBed.configureTestingModule({ providers: [
      MailboxReviewData,
      { provide: PreviewMailboxReviewGQL, useValue: { mutate: lookup } },
      { provide: ApplyMailboxReviewGQL, useValue: { mutate: decision } },
    ] });
    data = TestBed.inject(MailboxReviewData);
  });

  it('uses only private variables and requires a separate decision for clearance', async () => {
    const preview = { availableActions: ['CLEAR'], confirmation: 'opaque', errorCode: null };
    lookup.mockReturnValue(of({ data: { previewMailboxReview: preview } }));
    decision.mockReturnValue(of({ data: { applyMailboxReview: { errorCode: null } } }));
    const result = await data.preview(address, 'CLEAR');
    expect(result).toMatchObject(preview);
    expect(decision).not.toHaveBeenCalled();
    expect(await data.apply(address, 'CLEAR', result.confirmation!, true, true)).toBeNull();
    const options = { fetchPolicy: 'no-cache', errorPolicy: 'none',
      context: { queryDeduplication: false, privateSignal: expect.any(AbortSignal) } };
    expect(lookup).toHaveBeenCalledExactlyOnceWith({ ...options,
      variables: { input: { email: address, action: 'CLEAR' } } });
    expect(decision).toHaveBeenCalledExactlyOnceWith({ ...options,
      variables: { input: { email: address, action: 'CLEAR', confirmation: 'opaque',
        privatelyRecorded: true, ambiguityResolved: true } } });
  });

  it('never promotes an ineligible or malformed preview to a confirmation', async () => {
    const preview = { availableActions: ['RETAIN'], confirmation: 'opaque' };
    lookup.mockReturnValueOnce(of({ data: { previewMailboxReview: { ...preview, errorCode: 'NOT_AVAILABLE' } } }))
      .mockReturnValueOnce(of({ data: { previewMailboxReview: { ...preview, errorCode: null } } }))
      .mockReturnValueOnce(of({ data: { previewMailboxReview: { ...preview, errorCode: address } } }));
    expect(await data.preview(address, 'CLEAR')).toMatchObject({
      availableActions: ['RETAIN'], confirmation: null, errorCode: 'NOT_AVAILABLE',
    });
    for (let i = 0; i < 2; i++) {
      expect(await data.preview(address, 'CLEAR')).toEqual({ availableActions: [], errorCode: 'REVIEW_UNAVAILABLE' });
    }
  });

  it('allows only known refusals and never retries a dropped or incomplete response', async () => {
    decision.mockReturnValueOnce(throwError(() => new Error(address)))
      .mockReturnValueOnce(of({ data: {} }))
      .mockReturnValueOnce(of({ data: { applyMailboxReview: { errorCode: address } } }))
      .mockReturnValueOnce(of({ data: { applyMailboxReview: { errorCode: 'INVALID_PREVIEW' } } }));
    for (const expected of ['UNKNOWN_OUTCOME', 'UNKNOWN_OUTCOME', 'UNKNOWN_OUTCOME', 'INVALID_PREVIEW']) {
      expect(await data.apply(address, 'RETAIN', 'opaque', true, false)).toBe(expected);
    }
    expect(decision).toHaveBeenCalledTimes(4);
    expect(lookup).not.toHaveBeenCalled();
  });

  it('cancels the private transport on navigation and discards late results', async () => {
    lookup.mockReturnValue(NEVER);
    const pending = data.preview(address, 'RETAIN');
    const signal = lookup.mock.calls[0][0].context.privateSignal;
    TestBed.resetTestingModule();
    expect(signal.aborted).toBe(true);
    expect(await pending).toEqual({ availableActions: [], errorCode: 'REVIEW_UNAVAILABLE' });
  });
});

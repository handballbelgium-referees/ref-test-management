import { Location } from '@angular/common';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, ParamMap, Router } from '@angular/router';
import { BehaviorSubject, EMPTY, firstValueFrom, of, Subject, throwError } from 'rxjs';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  AcceptPrivacyNoticeGQL,
  CreateRefTestSessionGQL,
  GetRefTestByTokenGQL,
  WithdrawConsentGQL,
} from '../../../../graphql/generated';
import { PrivacyNotice, PrivacyNoticeData } from '../../privacy/privacy-notice-data';
import { REF_TEST_SESSION_TOKEN_STATE_KEY, REF_TEST_RECHECK, refTestStartIntent } from '../ref-test-token-state';
import { RefTestWelcome } from './ref-test-welcome';

describe('RefTestWelcome', () => {
  let welcome: RefTestWelcome;
  let withdrawalMutation: ReturnType<typeof vi.fn>;
  let acceptPrivacyNoticeMutation: ReturnType<typeof vi.fn>;
  let createRefTestSessionMutation: ReturnType<typeof vi.fn>;
  let fetchPrivacyNotice: ReturnType<typeof vi.fn>;
  let navigate: ReturnType<typeof vi.fn>;
  let routeParamMap: BehaviorSubject<ParamMap>;
  const revision = '70000000-0000-4000-8000-000000000001';
  const nextRevision = '70000000-0000-4000-8000-000000000002';
  const receipt = '80000000-0000-4000-8000-000000000001';
  const accepted = { data: { acceptPrivacyNotice: {
    participantRefTest: { id: 'attempt', noticeReceiptId: receipt }, errors: [],
  } } };
  function notice(language = 'en', edition = revision): PrivacyNotice {
    const noticeVersion = edition === revision ? 'notice-1' : 'notice-2';
    return {
      revision: edition, currentRevision: edition, superseded: false, format: 1,
      noticeVersion, noticeEffectiveDate: '2031-03-29', retentionYears: 3,
      controllerName: 'Test controller', controllerAddress: 'Test address', contactEmail: 'notice@example.invalid',
      serverTimeUtc: '2031-03-29T10:00:00Z', refreshAtUtc: '2031-03-29T23:00:00Z',
      document: {
        language, consent: 'Confirmation ' + language, linkLabel: 'Notice ' + language,
        title: 'Privacy', updated: '29/03/2031 ' + noticeVersion, sections: [],
      },
    };
  }
  const ready = {
    __typename: 'ParticipantRefTest',
    id: 'attempt',
    noticeOfferRevision: '17',
    status: 'PENDING',
    availability: 'READY',
    currentQuestionIndex: null,
    serverTimeUtc: '2031-03-29T10:00:00Z',
    opensAtUtc: '2031-03-29T09:00:00Z',
    startBeforeUtc: '2031-04-05T09:00:00Z',
    timeZoneId: 'Europe/Brussels',
    maxTimeInMinutes: 45,
    numberOfQuestions: 20,
  };
  const waiting = { ...ready, availability: 'WAITING', serverTimeUtc: '2031-03-19T09:00:00Z' };
  const running = { ...ready, status: 'IN_PROGRESS', availability: 'RUNNING' };
  const completed = { ...ready, status: 'COMPLETED', availability: 'COMPLETED' };
  const read = (test: object) => ({ data: { refTestByToken: test }, loading: false });
  const sessionFailure = of({ data: {
    createRefTestSession: { participantSessionDto: null, errors: [{ __typename: 'RefTestNotFoundError' }] },
  } });
  let fixture: ComponentFixture<RefTestWelcome>;
  let fetchAttempt: ReturnType<typeof vi.fn>;
  let currentNavigation: ReturnType<typeof vi.fn>;
  const page = () => fixture.nativeElement as HTMLElement;
  const button = (id: string) => page().querySelector<HTMLButtonElement>('[data-testid="' + id + '"]');
  const checkbox = () => page().querySelector<HTMLInputElement>('input[type=checkbox]');
  const link = () => page().querySelector<HTMLAnchorElement>('#exam-notice-link');
  const message = () => page().querySelector<HTMLElement>('#exam-notice-message');
  const focus = () => window.dispatchEvent(new Event('focus'));

  function show(test: object = ready) {
    fetchAttempt.mockReturnValue(of(read(test)));
    fixture = TestBed.createComponent(RefTestWelcome);
    welcome = fixture.componentInstance;
    fixture.detectChanges();
  }

  afterEach(() => {
    fixture?.destroy();
    TestBed.resetTestingModule();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });


  beforeEach(() => {
    withdrawalMutation = vi.fn().mockReturnValue(
      of({
        data: {
          withdrawConsent: {
            boolean: true,
            errors: [],
          },
        },
      }),
    );
    acceptPrivacyNoticeMutation = vi.fn().mockReturnValue(of(accepted));
    createRefTestSessionMutation = vi.fn().mockReturnValue(
      of({
        data: {
          createRefTestSession: {
            participantSessionDto: { sessionToken: 'rts1.session-token' },
            errors: [],
          },
        },
      }),
    );
    fetchPrivacyNotice = vi.fn().mockImplementation((language: string) => of(notice(language)));
    navigate = vi.fn().mockResolvedValue(true);
    routeParamMap = new BehaviorSubject(convertToParamMap({ token: 'participant-token' }));
    fetchAttempt = vi.fn();
    currentNavigation = vi.fn(() => null);

    TestBed.configureTestingModule({
      imports: [RefTestWelcome],
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        {
          provide: ActivatedRoute,
          useValue: {
            paramMap: routeParamMap,
          },
        },
        { provide: Router, useValue: { navigate, currentNavigation, events: EMPTY } },
        { provide: Location, useValue: { getState: () => null } },
        {
          provide: GetRefTestByTokenGQL,
          useValue: {
            fetch: fetchAttempt,
          },
        },
        { provide: PrivacyNoticeData, useValue: { read: fetchPrivacyNotice } },
        { provide: AcceptPrivacyNoticeGQL, useValue: { mutate: acceptPrivacyNoticeMutation } },
        { provide: CreateRefTestSessionGQL, useValue: { mutate: createRefTestSessionMutation } },
        { provide: WithdrawConsentGQL, useValue: { mutate: withdrawalMutation } },
      ],
    });
  });

  it('shows a queued acknowledgement only after the API accepts the request', () => {
    show();
    welcome.showWithdrawDialog.set(true);
    welcome.withdrawConsent();
    expect(withdrawalMutation).toHaveBeenCalledWith({
      variables: { input: { token: 'participant-token' } },
      useMutationLoading: false,
      fetchPolicy: 'no-cache',
    });
    expect(welcome.withdrawalQueued()).toBe(true);
    focus();
    expect(fetchAttempt).toHaveBeenCalledOnce();
    expect(welcome.refTest()).toBeNull();
  });

  it('requires a new opt-in for another invitation and ignores an old exchange response', () => {
    const old = new Subject();
    createRefTestSessionMutation.mockReturnValueOnce(old);
    show();
    welcome.chooseNotice(true);
    welcome.startRefTest();
    routeParamMap.next(convertToParamMap({ token: 'another-invitation' }));
    expect(welcome.privacyAccepted()).toBe(false);
    expect(welcome.acceptingPrivacyNotice()).toBe(false);
    old.next({ data: { createRefTestSession: { participantSessionDto: { sessionToken: 'rts1.old' } } } });
    expect(navigate).not.toHaveBeenCalled();
  });

  it.each(['notice', 'exchange', 'withdrawal'])(
    'clears an invitation revoked during %s and requires a fresh opt-in on its replacement', async phase => {
      show();
      welcome.chooseNotice(true);
      const errors = [{ __typename: 'RefTestNotFoundError' }];
      if (phase === 'withdrawal') {
        withdrawalMutation.mockReturnValueOnce(of({ data: { withdrawConsent: { boolean: null, errors } } }));
        welcome.showWithdrawDialog.set(true);
        welcome.withdrawConsent();
      } else {
        if (phase === 'notice') {
          acceptPrivacyNoticeMutation.mockReturnValueOnce(of({
            data: { acceptPrivacyNotice: { participantRefTest: null, errors } },
          }));
        } else {
          createRefTestSessionMutation.mockReturnValueOnce(sessionFailure);
        }
        welcome.startRefTest();
      }

      await fixture.whenStable();
      expect(welcome.refTest()).toBeNull();
      expect(welcome.privacyAccepted()).toBe(false);
      expect(welcome.showWithdrawDialog()).toBe(false);
      expect(page().querySelector('[role=alert]')?.textContent).toContain('examAccess.link');
      expect(page().querySelector('app-ref-test-details, input[type=checkbox]')).toBeNull();
      expect(button('check-availability')).toBeNull();
      const reads = fetchAttempt.mock.calls.length;
      focus();
      expect(fetchAttempt).toHaveBeenCalledTimes(reads);
      expect(navigate).not.toHaveBeenCalled();

      fetchAttempt.mockReturnValueOnce(of(read(waiting)));
      routeParamMap.next(convertToParamMap({ token: 'new-invitation' }));
      await fixture.whenStable();
      expect(button('start-exam')).toBeNull();
      focus();
      await fixture.whenStable();
      expect(page().querySelector<HTMLInputElement>('input[type=checkbox]')?.checked).toBe(false);
      expect(button('start-exam')?.disabled).toBe(true);
      expect(navigate).not.toHaveBeenCalled();
    },
  );

  it('offers an unchecked choice only after the pinned words arrive, with a separate link', () => {
    const pending = new Subject<PrivacyNotice>();
    fetchPrivacyNotice.mockReturnValueOnce(pending);
    show();
    expect(checkbox()).toBeNull();
    expect(button('start-exam')?.disabled).toBe(true);
    pending.next(notice());
    pending.complete();
    fixture.detectChanges();
    expect(checkbox()?.checked).toBe(false);
    expect(checkbox()?.disabled).toBe(false);
    expect(checkbox()?.labels?.[0].textContent).toContain('Confirmation en');
    expect(checkbox()?.getAttribute('aria-describedby')).toBe('exam-notice-version');
    expect(page().querySelector('#exam-notice-version')?.textContent).toContain('29/03/2031 notice-1');
    expect(page().querySelector('#exam-notice-version')?.textContent).toContain('English');
    const pinned = link()!;
    expect(pinned.textContent).toContain('Notice en');
    expect(pinned.getAttribute('href')).toBe('/privacy?revision=' + revision + '&lang=en');
    expect(pinned.target).toBe('_blank');
    expect(pinned.rel).toContain('noreferrer');
    expect(pinned.closest('label')).toBeNull();
    pinned.addEventListener('click', event => event.preventDefault(), { once: true });
    pinned.click();
    expect(checkbox()?.checked).toBe(false);
    expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
  });

  it.each([null, '0', '-1', '1.2'])('refuses an invalid attempt revision (%s) before fetching a notice', value => {
    show({ ...ready, noticeOfferRevision: value });
    expect(fetchPrivacyNotice).not.toHaveBeenCalled();
    expect(checkbox()).toBeNull();
    expect(message()?.textContent).toContain('ref_test.notice_unavailable');
    expect(button('start-exam')?.disabled).toBe(true);
  });

  it('retains the selection through a successful recheck but clears it when a notice becomes unavailable', () => {
    show();
    checkbox()!.click();
    focus();
    expect(welcome.privacyAccepted()).toBe(true);
    fetchPrivacyNotice.mockReturnValueOnce(throwError(() => new Error('test diagnostic')));
    focus();
    fixture.detectChanges();
    expect(welcome.privacyAccepted()).toBe(false);
    expect(checkbox()).toBeNull();
    expect(message()?.textContent).toContain('ref_test.notice_unavailable');
    expect(page().textContent).not.toContain('test diagnostic');
    focus();
    fixture.detectChanges();
    expect(checkbox()?.checked).toBe(false);
    expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
  });

  it.each(['edition', 'attempt'])('does not replace the chosen %s revision during the final availability check', kind => {
    show();
    welcome.chooseNotice(true);
    if (kind === 'edition') fetchPrivacyNotice.mockReturnValueOnce(of(notice('en', nextRevision)));
    else fetchAttempt.mockReturnValueOnce(of(read({ ...ready, noticeOfferRevision: '18' })));
    welcome.startRefTest();
    fixture.detectChanges();
    expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
    expect(checkbox()?.checked).toBe(false);
    expect(button('start-exam')?.disabled).toBe(true);
    expect(message()?.textContent).toContain('ref_test.notice_changed');
    expect(document.activeElement).toBe(message());
    expect(link()?.getAttribute('href')).toContain(kind === 'edition' ? nextRevision : revision);
  });

  it('checks the edition again at the server boundary even when the browser clock disagrees', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2099-01-01T00:00:00Z'));
    fetchPrivacyNotice.mockReturnValueOnce(of({ ...notice(), refreshAtUtc: '2031-03-29T10:00:01Z' }));
    show();
    welcome.chooseNotice(true);
    fetchPrivacyNotice.mockReturnValueOnce(of(notice('en', nextRevision)));
    vi.advanceTimersByTime(999);
    expect(welcome.privacyAccepted()).toBe(true);
    expect(fetchPrivacyNotice).toHaveBeenCalledOnce();
    vi.advanceTimersByTime(1);
    fixture.detectChanges();
    expect(fetchPrivacyNotice).toHaveBeenCalledTimes(2);
    expect(welcome.privacyAccepted()).toBe(false);
    expect(link()?.getAttribute('href')).toContain(nextRevision);
    expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
  });

  it.each(['read', 'acceptance', 'exchange'])('discards a late %s after changing language', async phase => {
    const late = new Subject();
    show();
    welcome.chooseNotice(true);
    const operation = phase === 'read' ? fetchPrivacyNotice
      : phase === 'acceptance' ? acceptPrivacyNoticeMutation : createRefTestSessionMutation;
    operation.mockReturnValueOnce(late);
    welcome.startRefTest();
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('fr', {});
    await firstValueFrom(translate.use('fr'));
    late.next(phase === 'read' ? notice() : phase === 'acceptance' ? accepted :
      { data: { createRefTestSession: { participantSessionDto: { sessionToken: 'rts1.old' } } } });
    late.complete();
    await fixture.whenStable();
    expect(fetchPrivacyNotice).toHaveBeenLastCalledWith('fr');
    expect(link()?.getAttribute('href')).toBe('/privacy?revision=' + revision + '&lang=fr');
    expect(checkbox()?.checked).toBe(false);
    expect(acceptPrivacyNoticeMutation).toHaveBeenCalledTimes(phase === 'read' ? 0 : 1);
    expect(createRefTestSessionMutation).toHaveBeenCalledTimes(phase === 'exchange' ? 1 : 0);
    expect(navigate).not.toHaveBeenCalled();
  });

  it.each([
    { id: 'another-attempt', noticeReceiptId: receipt },
    { id: 'attempt', noticeReceiptId: null },
    { id: 'attempt', noticeReceiptId: 'invalid' },
  ])('does not exchange an unmatched or missing receipt ($id, $noticeReceiptId)', result => {
    show();
    acceptPrivacyNoticeMutation.mockReturnValueOnce(of({
      data: { acceptPrivacyNotice: { participantRefTest: result, errors: [] } },
    }));
    welcome.chooseNotice(true);
    welcome.startRefTest();
    fixture.detectChanges();
    expect(acceptPrivacyNoticeMutation).toHaveBeenCalledOnce();
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
    expect(message()?.textContent).toContain('ref_test.notice_uncertain');
    expect(checkbox()?.checked).toBe(false);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('reconciles an uncertain confirmation without another write and resumes an already running attempt', () => {
    show();
    welcome.chooseNotice(true);
    fetchAttempt.mockReturnValueOnce(of(read(ready))).mockReturnValueOnce(of(read(running)));
    acceptPrivacyNoticeMutation.mockReturnValueOnce(throwError(() => new Error('test diagnostic')));
    welcome.startRefTest();
    expect(fetchAttempt).toHaveBeenCalledTimes(3);
    expect(acceptPrivacyNoticeMutation).toHaveBeenCalledOnce();
    expect(welcome.privacyAccepted()).toBe(false);
    expect(navigate).toHaveBeenCalledExactlyOnceWith(['/ref-test/take'], {
      replaceUrl: true, state: { [REF_TEST_SESSION_TOKEN_STATE_KEY]: 'rts1.session-token' },
    });
  });

  it.each([
    ['acceptance', 'PrivacyNoticeChangedError', 'changed'],
    ['acceptance', 'PrivacyNoticeUnavailableError', 'unavailable'],
    ['exchange', 'PrivacyNoticeChangedError', 'changed'],
    ['exchange', 'PrivacyNoticeUnavailableError', 'unavailable'],
  ])('handles %s refusal %s with a fresh review and no repeated write', (phase, __typename, reason) => {
    show();
    welcome.chooseNotice(true);
    const errors = [{ __typename }];
    if (phase === 'acceptance') {
      acceptPrivacyNoticeMutation.mockReturnValueOnce(of({
        data: { acceptPrivacyNotice: { participantRefTest: null, errors } },
      }));
    } else {
      createRefTestSessionMutation.mockReturnValueOnce(of({
        data: { createRefTestSession: { participantSessionDto: null, errors } },
      }));
    }
    welcome.startRefTest();
    fixture.detectChanges();
    expect(message()?.querySelector('app-banner')?.textContent).toContain('ref_test.notice_' + reason);
    expect(document.activeElement).toBe(message());
    expect(checkbox()?.checked).toBe(false);
    expect(acceptPrivacyNoticeMutation).toHaveBeenCalledOnce();
    expect(createRefTestSessionMutation).toHaveBeenCalledTimes(phase === 'exchange' ? 1 : 0);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('offers a deliberate retry after the router rejects a confirmed start', async () => {
    show();
    navigate.mockRejectedValueOnce(new Error('navigation failed'));
    welcome.chooseNotice(true);
    welcome.startRefTest();
    await vi.waitFor(() => expect(welcome.privacyAccepted()).toBe(false));
    await fixture.whenStable();
    expect(message()?.textContent).toContain('ref_test.notice_uncertain');
    welcome.chooseNotice(true);
    welcome.startRefTest();
    expect(navigate).toHaveBeenCalledTimes(2);
  });

  it('does not drop the withdrawal response during an edition rollover', () => {
    vi.useFakeTimers();
    const response = new Subject();
    withdrawalMutation.mockReturnValueOnce(response);
    fetchPrivacyNotice.mockReturnValueOnce(of({ ...notice(), refreshAtUtc: '2031-03-29T10:00:01Z' }));
    show();
    welcome.withdrawConsent();
    vi.advanceTimersByTime(2000);
    response.next({ data: { withdrawConsent: { boolean: true, errors: [] } } });
    expect(welcome.withdrawalQueued()).toBe(true);
    expect(fetchAttempt).toHaveBeenCalledOnce();
    expect(welcome.canStart()).toBe(false);
  });

  it('focuses a returned notice refusal after the asynchronous welcome lookup', () => {
    const delayed = new Subject();
    currentNavigation.mockReturnValue({ extras: { info: { kind: REF_TEST_RECHECK, reason: 'changed' } } });
    fetchAttempt.mockReturnValueOnce(delayed);
    show();
    expect(message()).toBeNull();
    delayed.next(read(ready));
    fixture.detectChanges();
    expect(message()?.textContent).toContain('ref_test.notice_changed');
    expect(document.activeElement).toBe(message());
  });

  it('requires consent, a fresh check and a successful exchange before tokenless navigation', () => {
    show();
    expect(button('start-exam')?.disabled).toBe(true);
    welcome.startRefTest();
    expect(fetchPrivacyNotice).toHaveBeenCalledExactlyOnceWith('en');
    expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
    const check = new Subject();
    fetchAttempt.mockReturnValueOnce(check);
    page().querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
    fixture.detectChanges();
    button('start-exam')!.click();
    welcome.startRefTest();
    expect(fetchAttempt).toHaveBeenCalledTimes(2);
    expect(fetchAttempt).toHaveBeenLastCalledWith({
      variables: { token: 'participant-token', includeNotice: true }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    expect(welcome.canStart()).toBe(false);
    check.next({ ...read(ready), loading: true });
    expect(fetchPrivacyNotice).toHaveBeenCalledOnce();
    check.next(read(ready));
    expect(fetchPrivacyNotice).toHaveBeenCalledTimes(2);
    expect(fetchPrivacyNotice).toHaveBeenLastCalledWith('en');
    expect(acceptPrivacyNoticeMutation).toHaveBeenCalledExactlyOnceWith({
      variables: { input: {
        token: 'participant-token', noticeVersion: 'notice-1', noticeLanguage: 'en', noticeRevision: revision,
        expectedAttemptId: 'attempt', noticeOfferRevision: '17',
      } },
      useMutationLoading: false, fetchPolicy: 'no-cache',
    });
    expect(createRefTestSessionMutation).toHaveBeenCalledWith({
      variables: { input: { token: 'participant-token' } },
      useMutationLoading: false, fetchPolicy: 'no-cache',
    });
    expect(navigate).toHaveBeenCalledWith(['/ref-test/take'], {
      replaceUrl: true, info: refTestStartIntent(receipt),
      state: { [REF_TEST_SESSION_TOKEN_STATE_KEY]: 'rts1.session-token' },
    });
    expect(JSON.stringify(navigate.mock.calls)).not.toContain(receipt);
  });

  it.each([running, { ...running, currentQuestionIndex: 2 }, completed])(
    'resumes $status with saved position $currentQuestionIndex without accepting privacy again',
    test => {
      show(test);
      expect(createRefTestSessionMutation).toHaveBeenCalledOnce();
      expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
      expect(fetchPrivacyNotice).not.toHaveBeenCalled();
      expect(navigate).toHaveBeenCalledWith(['/ref-test/take'], {
        replaceUrl: true, state: { [REF_TEST_SESSION_TOKEN_STATE_KEY]: 'rts1.session-token' },
      });
      expect(button('start-exam')).toBeNull();
    },
  );

  it.each(['PENDING', 'RELEASED'])(
    'exchanges a completed invitation past the start deadline with a %s review',
    reviewAvailability => {
      show({
        ...completed, serverTimeUtc: '2031-04-06T09:00:00Z',
        scoreAvailability: 'RELEASED', reviewAvailability, resultsSent: false,
      });
      expect(fetchAttempt).toHaveBeenCalledExactlyOnceWith({
        variables: { token: 'participant-token', includeNotice: true }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
      });
      expect(createRefTestSessionMutation).toHaveBeenCalledOnce();
      expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
      expect(navigate).toHaveBeenCalledExactlyOnceWith(['/ref-test/take'], {
        replaceUrl: true, state: { [REF_TEST_SESSION_TOKEN_STATE_KEY]: 'rts1.session-token' },
      });
    },
  );

  it('keeps only access status while exchanging a completed invitation', () => {
    createRefTestSessionMutation.mockReturnValueOnce(new Subject());
    show({
      ...completed, scoreAvailability: 'RELEASED', reviewAvailability: 'RELEASED',
      percentage: 90, selectedAnswerIds: ['selection'], questions: [{ id: 'item' }],
    });
    expect(welcome.refTest()).toEqual({ status: 'COMPLETED', availability: 'COMPLETED' });
    expect(welcome.resumingResults()).toBe(true);
    expect(button('start-exam')).toBeNull();
    expect(createRefTestSessionMutation).toHaveBeenCalledOnce();
  });

  it('retains a retry action on failed resume without an automatic exchange loop', () => {
    createRefTestSessionMutation.mockReturnValueOnce(of({
      data: { createRefTestSession: { participantSessionDto: { sessionToken: 'rts1.stale' } } },
      error: new Error(),
    }));
    show(completed);
    expect(welcome.sessionCreationError()).toBe(true);
    expect(welcome.resumingResults()).toBe(false);
    expect(navigate).not.toHaveBeenCalled();
    expect(button('start-exam')).toBeNull();
    expect(page().querySelector('app-ref-test-hero, app-ref-test-details, time')).toBeNull();
    expect(page().querySelector('[role=status]')?.textContent).toContain('participantPublication.revisit');
    expect(button('check-availability')?.textContent).toContain('participantPublication.open');
    focus();
    expect(createRefTestSessionMutation).toHaveBeenCalledOnce();
    button('check-availability')!.click();
    expect(createRefTestSessionMutation).toHaveBeenCalledTimes(2);
    expect(navigate).toHaveBeenCalledOnce();
  });

  it('clears a completed invitation refused at exchange and stops automatic retries', () => {
    createRefTestSessionMutation.mockReturnValueOnce(sessionFailure);
    show(completed);
    expect(welcome.refTest()).toBeNull();
    expect(page().querySelector('[role=alert]')?.textContent).toContain('examAccess.link');
    expect(button('check-availability')).toBeNull();
    focus();
    window.dispatchEvent(new Event('offline'));
    window.dispatchEvent(new Event('online'));
    expect(welcome.suspended()).toBe(false);
    expect(fetchAttempt).toHaveBeenCalledOnce();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('cancels the completed exchange offline and rechecks the invitation before reconnecting', async () => {
    const stale = new Subject();
    createRefTestSessionMutation.mockReturnValueOnce(stale);
    show(completed);
    window.dispatchEvent(new Event('offline'));
    stale.next({ data: { createRefTestSession: { participantSessionDto: { sessionToken: 'rts1.old' } } } });
    await fixture.whenStable();
    expect(page().querySelector('[role=status]')?.textContent).toContain('participantPublication.reconnect');
    expect(navigate).not.toHaveBeenCalled();
    fetchAttempt.mockReturnValueOnce(of(read({ __typename: 'RefTestNotFoundError' })));
    window.dispatchEvent(new Event('online'));
    expect(fetchAttempt).toHaveBeenCalledTimes(2);
    expect(createRefTestSessionMutation).toHaveBeenCalledOnce();
    expect(welcome.refTest()).toBeNull();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('discards a late completed read after switching to a rotated invitation', async () => {
    const late = new Subject();
    fetchAttempt.mockReturnValueOnce(late);
    show({ __typename: 'RefTestNotFoundError' });
    routeParamMap.next(convertToParamMap({ token: 'replaced-invitation' }));
    late.next(read(completed));
    await fixture.whenStable();
    expect(welcome.refTest()).toBeNull();
    expect(page().querySelector('[role=alert]')?.textContent).toContain('examAccess.link');
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('rechecks after a refused start without immediately redirecting a second time', () => {
    currentNavigation.mockReturnValue({ extras: { info: REF_TEST_RECHECK } });
    show(running);
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
    expect(welcome.privacyAccepted()).toBe(false);
    button('check-availability')!.click();
    expect(navigate).toHaveBeenCalledOnce();
  });

  it('stays on welcome if session creation fails validation after consent', () => {
    createRefTestSessionMutation.mockReturnValueOnce(of({ data: {
      createRefTestSession: { participantSessionDto: null, errors: [{ __typename: 'RefTestValidationError' }] },
    } }));
    show();
    welcome.chooseNotice(true);
    welcome.startRefTest();
    expect(welcome.sessionCreationError()).toBe(true);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('waits ten days using server time and shows the correct offsets before and after DST', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2099-01-01T00:00:00Z'));
    show(waiting);
    expect(welcome.canStart()).toBe(false);
    expect(button('start-exam')).toBeNull();
    expect(page().querySelector('input[type=checkbox]')).toBeNull();
    expect(fetchPrivacyNotice).not.toHaveBeenCalled();
    expect(page().querySelector('[role=status]')?.getAttribute('aria-atomic')).toBe('true');
    const times = page().querySelectorAll('time');
    expect(times[0].textContent).toContain('Europe/Brussels (UTC+01:00)');
    expect(times[1].textContent).toContain('Europe/Brussels (UTC+02:00)');
    expect(page().textContent).toContain('45');
    welcome.startRefTest();
    vi.advanceTimersByTime(10 * 86_400_000 - 1);
    expect(fetchAttempt).toHaveBeenCalledOnce();
    fetchAttempt.mockReturnValueOnce(of(read(ready)));
    vi.advanceTimersByTime(1);
    expect(fetchAttempt).toHaveBeenCalledTimes(2);
    expect(welcome.canStart()).toBe(true);
    expect(welcome.privacyAccepted()).toBe(false);
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('keeps focus on a single recheck while waiting and offers consent only once ready', () => {
    show({ ...waiting, timeZoneId: 'UTC' });
    const check = button('check-availability')!;
    const response = new Subject();
    fetchAttempt.mockReturnValueOnce(response);
    expect(page().querySelector('[role=status]')?.textContent).toContain('examAccess.WAITING');
    expect(page().querySelector('time')?.textContent).toContain('Europe/Brussels (UTC+01:00)');
    check.focus();
    check.click();
    fixture.detectChanges();
    expect(check.getAttribute('aria-disabled')).toBe('true');
    check.click();
    expect(fetchAttempt).toHaveBeenCalledTimes(2);
    response.next(read({ ...ready, timeZoneId: 'UTC' }));
    fixture.detectChanges();
    expect(document.activeElement).toBe(check);
    expect(check.getAttribute('aria-disabled')).toBe('false');
    expect(page().querySelector('[role=status]')?.textContent).toContain('examAccess.READY');
    expect(page().querySelector<HTMLInputElement>('input[type=checkbox]')?.checked).toBe(false);
    expect(button('start-exam')?.disabled).toBe(true);
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
  });

  it('pauses boundary checks while hidden and revalidates on return and reconnect', () => {
    vi.useFakeTimers();
    show(waiting);
    const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    document.dispatchEvent(new Event('visibilitychange'));
    vi.advanceTimersByTime(11 * 86_400_000);
    expect(fetchAttempt).toHaveBeenCalledOnce();
    hidden.mockReturnValue(false);
    fetchAttempt.mockReturnValue(of(read(ready)));
    document.dispatchEvent(new Event('visibilitychange'));
    expect(welcome.canStart()).toBe(true);
    window.dispatchEvent(new Event('offline'));
    expect(welcome.canStart()).toBe(false);
    fetchAttempt.mockReturnValue(of(read(waiting)));
    window.dispatchEvent(new Event('online'));
    expect(welcome.refTest()?.availability).toBe('WAITING');
    expect(fetchAttempt).toHaveBeenCalledTimes(3);
  });

  it('cancels a stale check and handles earlier closure at the exclusive cutoff', () => {
    vi.useFakeTimers();
    show(ready);
    const stale = new Subject();
    fetchAttempt.mockReturnValueOnce(stale);
    focus();
    expect(welcome.canStart()).toBe(false);
    fetchAttempt.mockReturnValueOnce(of(read({ ...ready, startBeforeUtc: '2031-03-29T10:00:01Z' })));
    focus();
    stale.next(read(running));
    expect(navigate).not.toHaveBeenCalled();
    fetchAttempt.mockReturnValue(of(read({ ...ready, status: 'EXPIRED', availability: 'CLOSED' })));
    vi.advanceTimersByTime(1000);
    fixture.detectChanges();
    expect(welcome.canStart()).toBe(false);
    expect(page().querySelector('[data-availability=CLOSED]')).not.toBeNull();
    expect(page().querySelector('[role=status]')?.textContent).toContain('examAccess.contact');
    expect(page().querySelector('input[type=checkbox]')).toBeNull();
    expect(button('check-availability')?.disabled).toBe(false);
    expect(button('start-exam')).toBeNull();
  });

  it.each([waiting, { ...ready, startBeforeUtc: '2031-03-29T10:10:00Z' }, { __typename: 'RefTestExpiredError' }])(
    'blocks an old tab when Start observes a changed window ($__typename, $availability)',
    fresh => {
      show();
      welcome.chooseNotice(true);
      fetchAttempt.mockReturnValueOnce(of(read(fresh)));
      welcome.startRefTest();
      expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
      expect(createRefTestSessionMutation).not.toHaveBeenCalled();
      expect(welcome.privacyAccepted()).toBe(false);
      expect(navigate).not.toHaveBeenCalled();
    },
  );

  it('cancels an exchange still pending when the deadline arrives', () => {
    vi.useFakeTimers();
    const near = { ...ready, startBeforeUtc: '2031-03-29T10:00:01Z' };
    createRefTestSessionMutation.mockReturnValueOnce(new Subject());
    show(near);
    welcome.chooseNotice(true);
    welcome.startRefTest();
    expect(welcome.acceptingPrivacyNotice()).toBe(true);
    fetchAttempt.mockReturnValueOnce(of(read({ __typename: 'RefTestExpiredError' })));
    vi.advanceTimersByTime(1000);
    expect(welcome.acceptingPrivacyNotice()).toBe(false);
    expect(welcome.error()).toBe('ref_test_expired_error');
    expect(navigate).not.toHaveBeenCalled();
  });

  it('announces a new start window when the server still permits starting', () => {
    show();
    welcome.chooseNotice(true);
    fetchAttempt.mockReturnValueOnce(of(read({ ...ready, startBeforeUtc: '2031-04-04T09:00:00Z' })));
    welcome.startRefTest();
    fixture.detectChanges();
    expect(page().querySelector('[role=status]')?.textContent).toContain('examAccess.changed');
    expect(button('start-exam')?.disabled).toBe(true);
    expect(acceptPrivacyNoticeMutation).not.toHaveBeenCalled();
  });

  it('distinguishes an ended timer during submission grace from a missed start deadline', () => {
    show({ ...running, availability: 'CLOSED' });
    expect(page().querySelector('[role=status]')?.textContent).toContain('examAccess.ended');
    expect(page().textContent).not.toContain('examAccess.finish');
    expect(createRefTestSessionMutation).not.toHaveBeenCalled();
  });

  it.each(['RefTestNotFoundError', 'RefTestExpiredError'])(
    'offers the original invitation after a direct visit with an expired session (%s)', __typename => {
      routeParamMap.next(convertToParamMap({ token: 'rts1.expired-session' }));
      show({ __typename });
      expect(page().textContent).toContain('examAccess.link');
      expect(page().textContent).not.toContain('rts1.');
      expect(button('check-availability')).toBeNull();
      expect(welcome.canStart()).toBe(false);
      fetchAttempt.mockReturnValue(of(read(ready)));
      routeParamMap.next(convertToParamMap({ token: 'other-invitation' }));
      expect(welcome.canStart()).toBe(true);
      expect(welcome.privacyAccepted()).toBe(false);
      expect(navigate).not.toHaveBeenCalled();
    },
  );

  it('does not trust stale data paired with a transport error and can recover', () => {
    show();
    fetchAttempt.mockReturnValueOnce(of({ ...read(running), error: new Error() }));
    focus();
    fixture.detectChanges();
    expect(welcome.refTest()).toBeNull();
    expect(welcome.error()).toBe('network');
    button('check-availability')!.click();
    expect(welcome.canStart()).toBe(true);
    expect(navigate).not.toHaveBeenCalled();
  });
});

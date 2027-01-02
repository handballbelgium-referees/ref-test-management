import { DOCUMENT, Location } from '@angular/common';
import {
  afterRenderEffect, Component, computed, DestroyRef, effect, ElementRef, inject, signal, viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, NavigationEnd, Router } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  catchError,
  distinctUntilChanged,
  EMPTY,
  filter,
  finalize,
  first,
  from,
  map,
  merge,
  of,
  Subject,
  switchMap,
  tap,
} from 'rxjs';
import {
  AcceptPrivacyNoticeGQL,
  CreateRefTestSessionGQL,
  GetRefTestByTokenGQL,
  GetRefTestByTokenQuery,
  WithdrawConsentGQL,
} from '../../../../graphql/generated';
import { isNoticeRevision, PrivacyNotice, PrivacyNoticeData } from '../../privacy/privacy-notice-data';
import { IsolatedBannerManager } from '../../services/banner';
import { Banner } from '../../shared/components/banner/banner';
import { toSnakeCase } from '../../shared/utils/string-utils';
import { RefTestError } from '../components/ref-test-error/ref-test-error';
import { WithdrawConsentDialog } from '../components/withdraw-consent-dialog/withdraw-consent-dialog';
import {
  isRefTestSessionToken,
  REF_TEST_RECHECK,
  REF_TEST_SESSION_TOKEN_STATE_KEY,
  noticeRecheckReason,
  refTestStartIntent,
  resolveRefTestToken,
} from '../ref-test-token-state';
import { RefTestDetails } from './components/ref-test-details/ref-test-details';
import { RefTestHero } from './components/ref-test-hero/ref-test-hero';
import { RefTestInstructions } from './components/ref-test-instructions/ref-test-instructions';

type Participant = Extract<GetRefTestByTokenQuery['refTestByToken'], { __typename: 'ParticipantRefTest' }>;
type WelcomeState = Pick<Participant, 'status' | 'availability'> & { details?: Participant };
type Choice = Readonly<{
  expectedAttemptId: string;
  noticeOfferRevision: string;
  noticeLanguage: string;
  noticeRevision: string;
  noticeVersion: string;
}>;
type NoticeReason = 'changed' | 'unavailable' | 'uncertain';
type Action = 'pause' | 'refresh' | 'start' | 'withdraw';

@Component({
  selector: 'app-ref-test-welcome',
  imports: [
    Banner,
    TranslatePipe,
    RefTestHero,
    RefTestError,
    RefTestDetails,
    RefTestInstructions,
    WithdrawConsentDialog,
  ],
  templateUrl: './ref-test-welcome.html',
  host: {
    class: 'block',
    '(window:focus)': 'refresh()',
    '(window:online)': 'refresh()',
    '(window:offline)': 'pause()',
    '(document:visibilitychange)': 'refresh()',
    '(window:pageshow)': '$event.persisted && refresh()',
  },
})
export class RefTestWelcome {
  private readonly _route = inject(ActivatedRoute);
  private readonly _router = inject(Router);
  private readonly _location = inject(Location);
  private readonly _getRefTestByTokenGQL = inject(GetRefTestByTokenGQL);
  private readonly noticeData = inject(PrivacyNoticeData);
  private readonly translate = inject(TranslateService);
  private readonly language = computed(() => this.translate.currentLang() || 'en');
  private readonly _acceptPrivacyNoticeGQL = inject(AcceptPrivacyNoticeGQL);
  private readonly _createRefTestSessionGQL = inject(CreateRefTestSessionGQL);
  private readonly _withdrawConsentGQL = inject(WithdrawConsentGQL);
  private readonly _destroyRef = inject(DestroyRef);

  private readonly noticeMessage = viewChild<ElementRef<HTMLElement>>('noticeMessage');
  private readonly selection = signal<Choice | null>(null);
  protected readonly offer = signal<{ choice: Choice; notice: PrivacyNotice } | null>(null);
  protected readonly messages = new IsolatedBannerManager();
  protected readonly languageNames: Record<string, string> = {
    en: 'English', nl: 'Nederlands', fr: 'Français', de: 'Deutsch',
  };
  protected readonly noticeReason = signal<NoticeReason | null>(null);
  readonly privacyAccepted = computed(() => !!this.selection() && this.selection() === this.offer()?.choice);
  readonly acceptingPrivacyNotice = signal(false);
  readonly sessionCreationError = signal(false);

  readonly showWithdrawDialog = signal(false);
  readonly withdrawing = signal(false);
  readonly withdrawError = signal(false);
  readonly withdrawalQueued = signal(false);
  readonly refTest = signal<WelcomeState | null>(null);
  readonly completed = computed(() => this.refTest()?.availability === 'COMPLETED');
  readonly error = signal<string | null>(null);
  readonly checking = signal(false);
  readonly resumingResults = signal(false);
  readonly loading = computed(() => this.checking() && !this.refTest());
  readonly awaitingRetry = signal(false);
  readonly scheduleChanged = signal(false);
  readonly suspended = signal(false);
  readonly canStart = computed(() =>
    this.refTest()?.status === 'PENDING' && this.refTest()?.availability === 'READY' &&
    this.offer()?.choice.noticeLanguage === this.language() && !this.checking() && !this.suspended() && !this.acceptingPrivacyNotice() &&
    !this.withdrawing() && !this.withdrawalQueued(),
  );

  private readonly document = inject(DOCUMENT);
  private readonly actions = new Subject<Action>();
  private token = '';
  private editionBoundary?: ReturnType<typeof setTimeout>;
  private boundary?: ReturnType<typeof setTimeout>;
  private navigating = false;

  constructor() {
    // All reads and exchanges belong to one invitation. A new read cancels an older
    // response, including a session exchange for a different participant.
    this.actions.pipe(
      switchMap(action => {
        clearTimeout(this.boundary);
        if (action === 'pause' || !this.token || this.withdrawalQueued()) return EMPTY;
        return action === 'withdraw' ? this.withdraw(this.token) : this.check(this.token, action);
      }),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe();
    this._destroyRef.onDestroy(() => {
      clearTimeout(this.boundary);
      clearTimeout(this.editionBoundary);
    });
    this.translate.onLangChange.pipe(takeUntilDestroyed(this._destroyRef)).subscribe(() => {
      if (!this.token || this.navigating || this.withdrawing() || this.withdrawalQueued() ||
          this.refTest()?.availability !== 'READY') return;
      this.actions.next('pause');
      this.clearNotice('changed');
      this.refresh();
    });
    effect(() => {
      const reason = this.noticeReason();
      this.language();
      this.messages.status(reason ? this.translate.instant('ref_test.notice_' + reason) : null, true);
    });
    afterRenderEffect(() => {
      if (this.noticeReason()) this.noticeMessage()?.nativeElement.focus();
    });

    // Angular may reuse the tokenless welcome route for a second invitation.
    merge(this._route.paramMap, this._router.events.pipe(filter(e => e instanceof NavigationEnd),
      map(() => this._route.snapshot.paramMap))).pipe(
      map(params => resolveRefTestToken(
        params.get('token'), this._router.currentNavigation()?.extras.state, this._location.getState(),
      ) ?? ''),
      distinctUntilChanged(),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(token => {
      this.actions.next('pause');
      this.token = token;
      this.navigating = false;
      this.suspended.set(false);
      this.refTest.set(null);
      this.scheduleChanged.set(false);
      this.error.set(token ? null : 'ref_test_not_found_error');
      const info = this._router.currentNavigation()?.extras.info;
      this.clearNotice(noticeRecheckReason(info));
      this.sessionCreationError.set(false);
      this.showWithdrawDialog.set(false);
      this.withdrawError.set(false);
      this.withdrawalQueued.set(false);
      this.awaitingRetry.set(info === REF_TEST_RECHECK);
      this.refresh();
    });
  }

  protected refresh(): void {
    if (!this.token || this.navigating || this.withdrawing() || this.withdrawalQueued()) return;
    if (this.document.hidden || this.document.defaultView?.navigator.onLine === false) {
      this.pause();
      return;
    }
    this.suspended.set(false);
    if (!this.acceptingPrivacyNotice() && !this.resumingResults()) this.actions.next('refresh');
  }

  protected pause(): void {
    if (!this.token || this.navigating || this.withdrawing()) return;
    this.suspended.set(true);
    if (this.acceptingPrivacyNotice()) this.clearNotice('uncertain');
    this.actions.next('pause');
  }

  protected retry(): void {
    if (this.checking() || this.resumingResults() || this.acceptingPrivacyNotice()) return;
    this.awaitingRetry.set(false);
    this.sessionCreationError.set(false);
    this.refresh();
  }

  startRefTest(): void {
    if (!this.canStart() || !this.privacyAccepted() || this.navigating) return;
    this.scheduleChanged.set(false);
    this.noticeReason.set(null);
    this.sessionCreationError.set(false);
    this.awaitingRetry.set(false);
    this.actions.next('start');
  }

  private check(token: string, action: 'refresh' | 'start') {
    const previous = this.refTest()?.details;
    const captured = action === 'start' ? this.selection() : null;
    const language = this.language();
    this.checking.set(true);
    this.error.set(null);
    return this._getRefTestByTokenGQL.fetch({
      variables: { token, includeNotice: true },
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }).pipe(
      filter(result => !('loading' in result && result.loading)),
      first(),
      switchMap(result => {
        const test = result.data?.refTestByToken;
        if (result.error || !test) return this.unavailable('network');
        if (test.__typename === 'RefTestNotFoundError' ||
          (test.__typename === 'RefTestExpiredError' && isRefTestSessionToken(token))) {
          return this.invitationRequired();
        }
        if (test.__typename !== 'ParticipantRefTest') return this.unavailable(toSnakeCase(test.__typename));

        const resume = (test.status === 'IN_PROGRESS' && test.availability === 'RUNNING') ||
          (test.status === 'COMPLETED' && test.availability === 'COMPLETED');
        const pending = test.status === 'PENDING' &&
          (test.availability === 'WAITING' || test.availability === 'READY');
        if (!resume && !pending && test.availability !== 'CLOSED') return this.unavailable('general');

        if (test.status === 'COMPLETED' && !resume) return this.invitationRequired();
        // The take route reads the attempt again with the exchanged credential. Never
        // retain answers, a grade or participant details on the resume/retry screen.
        const { status, availability } = test;
        this.refTest.set(resume ? { status, availability } : { status, availability, details: test });
        if (resume) {
          this.scheduleChanged.set(false);
          this.clearNotice();
          // A refused start or failed exchange needs a deliberate retry, not a redirect loop.
          if (this.awaitingRetry()) return EMPTY;
          return this.exchange(token);
        }

        if (test.availability === 'CLOSED') {
          this.clearNotice();
          return EMPTY;
        }
        if (!this.scheduleBoundary(test)) return this.unavailable('general');

        // If a schedule changed since the participant read it, show the new times first.
        const changed = previous && (previous.id !== test.id || previous.opensAtUtc !== test.opensAtUtc ||
          previous.startBeforeUtc !== test.startBeforeUtc || previous.timeZoneId !== test.timeZoneId ||
          previous.maxTimeInMinutes !== test.maxTimeInMinutes);
        if (test.availability !== 'READY') {
          this.scheduleChanged.set(false);
          this.clearNotice();
          return EMPTY;
        }
        if (changed) {
          this.scheduleChanged.set(true);
          this.clearNotice('changed');
        }
        return this.readNotice(test, language, captured);
      }),
      catchError(() => this.unavailable('network')),
      finalize(() => this.checking.set(false)),
    );
  }

  private unavailable(error: string) {
    this.refTest.set(null);
    this.showWithdrawDialog.set(false);
    this.clearNotice();
    this.error.set(error);
    return EMPTY;
  }

  private invitationRequired() {
    clearTimeout(this.boundary);
    this.token = '';
    return this.unavailable('ref_test_not_found_error');
  }

  private scheduleBoundary(test: Participant): boolean {
    const opens = Date.parse(test.opensAtUtc);
    const closes = Date.parse(test.startBeforeUtc);
    const now = Date.parse(test.serverTimeUtc);
    const next = test.availability === 'WAITING' ? opens : closes;
    if (![opens, closes, now].every(Number.isFinite) || opens >= closes || next < now ||
        (test.availability === 'READY' && now < opens)) return false;
    // The client clock never grants access. Wake once to ask the server, with a bound
    // below the browser's signed 32-bit timeout limit even for very distant openings.
    this.boundary = setTimeout(() => {
      this.actions.next('pause');
      this.refresh();
    }, Math.min(2_147_000_000, Math.max(250, next - now)));
    return true;
  }

  chooseNotice(checked: boolean): void {
    this.selection.set(checked && this.canStart() ? this.offer()?.choice ?? null : null);
    if (this.selection()) this.noticeReason.set(null);
  }

  private clearNotice(reason: NoticeReason | null = null): void {
    clearTimeout(this.editionBoundary);
    this.offer.set(null);
    this.selection.set(null);
    this.noticeReason.set(reason);
  }

  private readNotice(test: Participant, language: string, captured: Choice | null) {
    const attemptRevision = test.noticeOfferRevision;
    if (!attemptRevision || !/^[1-9]\d{0,18}$/.test(attemptRevision)) {
      this.clearNotice('unavailable');
      return EMPTY;
    }
    return this.noticeData.read(language).pipe(
      catchError(() => of(null)),
      switchMap(notice => {
        if (!notice || notice.document.language !== language || language !== this.language()) {
          this.clearNotice('unavailable');
          return EMPTY;
        }

        clearTimeout(this.editionBoundary);
        // This is a refresh hint. Only the server can decide which edition is effective.
        this.editionBoundary = setTimeout(() => {
          this.actions.next('pause');
          this.refresh();
        }, Math.max(250, Date.parse(notice.refreshAtUtc) - Date.parse(notice.serverTimeUtc)));

        const choice: Choice = Object.freeze({
          expectedAttemptId: test.id, noticeOfferRevision: attemptRevision, noticeLanguage: language,
          noticeRevision: notice.revision, noticeVersion: notice.noticeVersion,
        });
        const previous = this.offer()?.choice;
        const unchanged = previous && previous.expectedAttemptId === choice.expectedAttemptId &&
          previous.noticeOfferRevision === choice.noticeOfferRevision && previous.noticeLanguage === language &&
          previous.noticeRevision === choice.noticeRevision && previous.noticeVersion === choice.noticeVersion;
        if (!unchanged) {
          this.selection.set(null);
          this.offer.set({ choice, notice });
          if (previous) this.noticeReason.set('changed');
        }
        // Never reconstruct the submitted decision from a subsequent response.
        if (!captured || captured !== this.selection() || captured !== this.offer()?.choice) return EMPTY;
        return this.acceptAndExchange(this.token, captured);
      }),
    );
  }

  private recover(reason: NoticeReason) {
    this.navigating = false;
    this.clearNotice(reason);
    // A response may have been lost after the write. Re-read state, never resubmit a choice.
    this.actions.next('refresh');
    return EMPTY;
  }

  private acceptAndExchange(token: string, choice: Choice) {
    this.acceptingPrivacyNotice.set(true);
    return this._acceptPrivacyNoticeGQL.mutate({
      variables: { input: { token, ...choice } },
      useMutationLoading: false,
      fetchPolicy: 'no-cache',
    }).pipe(
      filter(result => !result.loading),
      first(),
      switchMap(result => {
        const payload = result.data?.acceptPrivacyNotice;
        if (result.error || !payload) return this.recover('uncertain');
        if (payload.errors?.some(error => error.__typename === 'RefTestNotFoundError'))
          return this.invitationRequired();
        if (payload.errors?.length) return this.recover(
          payload.errors.some(error => error.__typename === 'PrivacyNoticeUnavailableError') ? 'unavailable' : 'changed',
        );
        const accepted = payload.participantRefTest;
        if (accepted?.id !== choice.expectedAttemptId || !accepted.noticeReceiptId ||
            !isNoticeRevision(accepted.noticeReceiptId)) return this.recover('uncertain');
        if (this.selection() !== choice || choice.noticeLanguage !== this.language()) return EMPTY;
        return this.exchange(token, accepted.noticeReceiptId);
      }),
      catchError(() => this.recover('uncertain')),
      finalize(() => this.acceptingPrivacyNotice.set(false)),
    );
  }

  private exchange(token: string, receipt?: string) {
    this.resumingResults.set(!receipt);
    return this._createRefTestSessionGQL.mutate({
      variables: { input: { token } },
      useMutationLoading: false,
      fetchPolicy: 'no-cache',
    }).pipe(
      filter(r => !r.loading),
      first(),
      switchMap(result => {
        const payload = result.data?.createRefTestSession;
        if (result.error) return receipt ? this.recover('uncertain') : of(false);
        if (payload?.errors?.length && (this.completed() ||
          payload.errors.some(error => error.__typename === 'RefTestNotFoundError'))) {
          return this.invitationRequired();
        }
        if (receipt && payload?.errors?.some(error => error.__typename === 'PrivacyNoticeChangedError'))
          return this.recover('changed');
        if (receipt && payload?.errors?.some(error => error.__typename === 'PrivacyNoticeUnavailableError'))
          return this.recover('unavailable');
        const credential = payload?.participantSessionDto?.sessionToken;
        if (!credential || !isRefTestSessionToken(credential) || payload?.errors?.length) {
          return of(false);
        }
        this.navigating = true;
        return from(this._router.navigate(['/ref-test/take'], {
          replaceUrl: true,
          state: { [REF_TEST_SESSION_TOKEN_STATE_KEY]: credential },
          ...(receipt && { info: refTestStartIntent(receipt) }),
        }));
      }),
      catchError(() => receipt ? this.recover('uncertain') : of(false)),
      tap(navigated => {
        if (navigated) return;
        this.navigating = false;
        if (receipt) this.clearNotice('uncertain');
        this.awaitingRetry.set(true);
        this.sessionCreationError.set(true);
      }),
      finalize(() => this.resumingResults.set(false)),
    );
  }

  cancelWithdrawal(): void {
    this.showWithdrawDialog.set(false);
    if (this.withdrawError()) this.refresh();
  }

  withdrawConsent(): void {
    if (!this.token || this.withdrawing() || this.withdrawalQueued() || this.navigating) return;
    this.actions.next('withdraw');
  }

  private withdraw(token: string) {
    // A scheduled edition refresh must never cancel an in-flight withdrawal.
    clearTimeout(this.editionBoundary);
    this.withdrawError.set(false);
    this.withdrawing.set(true);
    return this._withdrawConsentGQL.mutate({
      variables: { input: { token } },
      useMutationLoading: false,
      fetchPolicy: 'no-cache',
    }).pipe(
      first(),
      tap(result => {
        const payload = result.data?.withdrawConsent;
        if (payload?.errors?.some(error => error.__typename === 'RefTestNotFoundError')) {
          this.invitationRequired();
          return;
        }
        if (!payload?.boolean || payload.errors?.length) {
          this.withdrawError.set(true);
          return;
        }
        this.showWithdrawDialog.set(false);
        this.withdrawalQueued.set(true);
        this.token = '';
        this.clearNotice();
        this.refTest.set(null);
      }),
      catchError(() => {
        this.withdrawError.set(true);
        return EMPTY;
      }),
      finalize(() => this.withdrawing.set(false)),
    );
  }
}

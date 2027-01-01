import {
  afterNextRender, Component, computed, DestroyRef, effect, ElementRef, inject, Injector, signal, viewChild,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { MailboxReviewAction } from '../../../graphql/generated';
import { Permissions } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { StaffSession } from '../auth/services/staff-session';
import { IsolatedBannerManager } from '../services/banner';
import { Banner } from '../shared/components/banner/banner';
import { LocalizedDate } from '../shared/pipes/localized-date';
import { MailboxReviewData, type MailboxReviewError, type MailboxReviewPreview } from './mailbox-review-data';

const actions = {
  RECORD_DISPUTE: 'recordDispute', RETAIN: 'retain', ACKNOWLEDGE: 'acknowledge', CLEAR: 'clear',
} as const satisfies Record<MailboxReviewAction, string>;

const errors: Record<MailboxReviewError, string> = {
  INVALID_INPUT: 'invalidInput', NOT_AVAILABLE: 'notAvailable', FORBIDDEN: 'forbidden',
  INVALID_PREVIEW: 'invalidPreview', REVIEW_UNAVAILABLE: 'unavailable', UNKNOWN_OUTCOME: 'unknownOutcome',
};

@Component({
  selector: 'app-mailbox-review',
  templateUrl: './mailbox-review.html',
  imports: [Banner, LocalizedDate, RouterLink, TranslatePipe],
  providers: [MailboxReviewData],
  host: { '(window:pagehide)': 'clear()' },
})
export class MailboxReview {
  private readonly data = inject(MailboxReviewData);
  private readonly permissions = inject(PermissionsService);
  private readonly session = inject(StaffSession);
  private readonly translate = inject(TranslateService);
  private readonly destroy = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly email = viewChild<ElementRef<HTMLInputElement>>('email');
  private readonly heading = viewChild<ElementRef<HTMLElement>>('reviewHeading');
  private readonly previewButton = viewChild<ElementRef<HTMLButtonElement>>('previewButton');
  protected readonly authorized = computed(() => !!this.session.viewer() &&
    this.permissions.hasPermission(Permissions.Privacy.ReviewMailbox));
  protected readonly notices = new IsolatedBannerManager();
  protected readonly labels = actions;
  protected readonly options = Object.keys(actions) as MailboxReviewAction[];
  protected readonly action = signal<MailboxReviewAction>('RECORD_DISPUTE');
  protected readonly pending = signal<'preview' | 'apply' | null>(null);
  protected readonly alternatives = signal<MailboxReviewAction[]>([]);
  protected readonly review = signal<MailboxReviewPreview | null>(null);
  protected readonly recorded = signal(false);
  protected readonly resolved = signal(false);
  protected readonly confirmed = computed(() =>
    this.recorded() && (this.action() !== 'CLEAR' || this.resolved()));
  private reviewedAddress = '';

  constructor() {
    // A routine beforeWrite check temporarily conceals the form. Only suspended
    // work, an outage or loss of the verified grant should discard a decision.
    this.destroy.onDestroy(this.session.onSuspend(() => {
      if (this.pending()) {
        const applying = this.pending() === 'apply';
        this.pending.set(null);
        this.problem(applying ? 'UNKNOWN_OUTCOME' : 'REVIEW_UNAVAILABLE');
      }
    }));
    this.destroy.onDestroy(this.session.onRetire(() => this.clear()));
    this.destroy.onDestroy(() => this.clear());
    // StaffSession preserves the same grant array across routine renewals.
    // A replacement snapshot requires a new preview even if this grant remains.
    let grants = this.session.viewer()?.grants;
    effect(() => {
      const current = this.session.viewer()?.grants;
      if (!this.authorized() || this.session.phase() === 'unavailable' || current !== grants) this.clear();
      grants = current;
    });
  }

  protected clear(): void {
    const input = this.email()?.nativeElement;
    if (input) input.value = '';
    this.pending.set(null);
    this.action.set('RECORD_DISPUTE');
    this.invalidate();
  }

  protected invalidate(): void {
    this.reviewedAddress = '';
    this.review.set(null);
    this.alternatives.set([]);
    this.recorded.set(false);
    this.resolved.set(false);
    this.notices.clear();
  }

  protected select(value: string): void {
    const action = this.options.find(option => option === value);
    if (!action || this.pending()) return;
    this.invalidate();
    this.action.set(action);
  }

  protected cancel(): void {
    if (this.pending()) return;
    this.invalidate();
    this.focus('preview');
  }

  protected async preview(): Promise<void> {
    if (this.pending() || this.review() || !this.authorized() || !this.session.fresh()) return;
    const input = this.email()?.nativeElement;
    if (!input) return;
    this.invalidate();
    const address = input.value;
    if (!input.validity.valid || address.length > 256 || address.includes('*')) {
      this.problem('INVALID_INPUT');
      return;
    }

    const lifetime = this.session.lifetime;
    const action = this.action();
    this.pending.set('preview');
    const result = await this.data.preview(address, action);
    if (this.destroy.destroyed || lifetime.aborted || !this.authorized()) return;
    this.pending.set(null);
    if (input.value !== address || this.action() !== action) return;
    if (result.errorCode) {
      this.problem(result.errorCode);
      if (result.errorCode === 'NOT_AVAILABLE') this.alternatives.set(result.availableActions);
      return;
    }
    if (!result.confirmation || !result.availableActions.includes(action) ||
        (action === 'ACKNOWLEDGE' && (!result.interruption || !result.receivedAtUtc))) {
      this.problem('REVIEW_UNAVAILABLE');
      return;
    }
    this.reviewedAddress = address;
    this.review.set(result);
    this.focus('heading');
  }

  protected async apply(): Promise<void> {
    const confirmation = this.review()?.confirmation;
    if (!confirmation || this.pending() || !this.confirmed() || !this.authorized() || !this.session.fresh()) return;
    if (this.email()?.nativeElement.value !== this.reviewedAddress) {
      this.problem('INVALID_PREVIEW');
      return;
    }
    const lifetime = this.session.lifetime;
    this.pending.set('apply');
    const error = await this.data.apply(this.reviewedAddress, this.action(), confirmation,
      this.recorded(), this.resolved());
    if (this.destroy.destroyed || lifetime.aborted || !this.authorized()) return;
    this.pending.set(null);
    if (error) {
      this.problem(error);
      return;
    }
    this.clear();
    this.notices.success(this.translate.instant('mailboxReview.success'), '', 0);
    this.focus('email');
  }

  private problem(code: MailboxReviewError): void {
    if (code === 'FORBIDDEN' || code === 'REVIEW_UNAVAILABLE') this.clear();
    else this.invalidate();
    const type = code === 'UNKNOWN_OUTCOME' || code === 'INVALID_PREVIEW' ? 'warning' : 'error';
    this.notices[type](this.translate.instant('mailboxReview.errors.' + errors[code]), '', 0);
    if (code === 'FORBIDDEN') this.permissions.denyMailboxReview();
    this.focus(code === 'INVALID_PREVIEW' || code === 'UNKNOWN_OUTCOME' ? 'preview' : 'email');
  }

  private focus(target: 'email' | 'heading' | 'preview'): void {
    afterNextRender(() => {
      if (this.session.locked() || !this.authorized()) return;
      const element = target === 'heading' ? this.heading() : target === 'email' ? this.email() : this.previewButton();
      element?.nativeElement.focus();
    }, { injector: this.injector });
  }
}

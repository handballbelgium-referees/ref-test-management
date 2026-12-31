import {
  afterNextRender, Component, computed, effect, ElementRef, inject, Injector,
  linkedSignal, resource, signal, untracked,
} from '@angular/core';
import { form, FormField } from '@angular/forms/signals';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { timer } from 'rxjs';
import {
  AddExamSessionEntriesInput, RefTestStatus, RetryExamSessionEntriesInput,
} from '../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { ScoringSettings } from '../ref-tests/create/components/scoring-settings/scoring-settings';
import { validScoringDefaults } from '../ref-tests/create/scoring-draft';
import { RescheduleDialog } from '../ref-tests/detail/components/ref-test-detail-tab/components/dialogs/reschedule-dialog/reschedule-dialog';
import { ScheduleSummary } from '../ref-tests/detail/components/ref-test-detail-tab/components/timeline-card/timeline-card';
import { RefTestUIHelpers } from '../ref-tests/list/services/ref-test-ui-helpers';
import { Banner } from '../shared/components/banner/banner';
import { ScoringResult } from '../shared/scoring-result';
import { LocalizedDate } from '../shared/pipes/localized-date';
import {
  ExamSessionData, RosterEntry, SessionDetail, SessionReceipt, SessionResults,
} from './exam-session-data';
import { duplicateMailboxes, validParticipant, validSessionText } from './exam-session-review';

type Action = { kind: 'add'; input: AddExamSessionEntriesInput }
  | { kind: 'retry'; version: number; input: RetryExamSessionEntriesInput };
const blank = () => ({ firstName: '', lastName: '', email: '' });
const grants = Permissions.RefTests;

@Component({
  imports: [Banner, FormField, LocalizedDate, RescheduleDialog, RouterLink, ScheduleSummary, ScoringResult, ScoringSettings, TranslatePipe],
  selector: 'app-exam-session-detail',
  templateUrl: './exam-session-detail.html',
})
export class ExamSessionDetail {
  private readonly data = inject(ExamSessionData);
  private readonly permissions = inject(PermissionsService);
  private readonly translate = inject(TranslateService);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly params = toSignal(inject(ActivatedRoute).paramMap, { requireSync: true });
  private readonly id = computed(() => this.params().get('id') ?? '');
  private readonly now = toSignal(timer(0, 1000), { initialValue: 0 });
  private readonly access = computed(() => ExamSessionAccess.detail.every(p => this.has(p))
    ? this.data.accessKey() : '');
  private readonly context = computed(() => ({ id: this.id(), access: this.access() }));
  protected readonly uiHelpers = inject(RefTestUIHelpers);
  protected readonly online = this.data.online;
  protected readonly canList = computed(() => this.has(grants.ViewExamSessions));
  protected readonly canOpen = computed(() => this.has(grants.ViewDetail));
  protected readonly canApprove = computed(() => this.has(grants.Approve));
  protected readonly canAdd = computed(() => this.has(grants.Create) && this.has(grants.AddExamSessionEntries));
  protected readonly canRetry = computed(() => this.has(grants.Create) && this.has(grants.RetryExamSessionEntries));
  protected readonly cursors = linkedSignal({ source: this.context, computation: (): string[] => [] });
  protected readonly page = resource({
    params: () => {
      const { id, access } = this.context();
      return id && access && this.online() ? { id, access, after: this.cursors().at(-1) ?? null } : undefined;
    },
    loader: async ({ params, abortSignal }) => {
      try {
        return { session: await this.data.detail(params.id, params.after), updated: new Date(), changed: false };
      } catch (error) {
        if (abortSignal.aborted || !(error instanceof Error && error.message === 'EXAM_SESSION_CHANGED')) throw error;
        // A start or submission raced the header read. Never join two different snapshots.
        return { session: await this.data.detail(params.id, params.after), updated: new Date(), changed: true };
      }
    },
  });
  protected readonly denied = computed(() =>
    !this.access() || this.page.error()?.message === 'EXAM_SESSION_DENIED');
  protected readonly session = computed(() => this.page.hasValue() ? this.page.value().session : null);
  protected readonly policy = computed(() => {
    const policy = this.session()?.settings.scoringPolicy;
    return validScoringDefaults(policy) && policy.origin && policy.frozenAtUtc && policy.version === 1
      ? policy : null;
  });
  protected readonly canReschedule = computed(() => this.has(grants.RescheduleExamSession)
    && this.session()?.canReschedule === true && !this.session()?.rosterLockedAtUtc);
  protected readonly scheduling = signal(false);
  private readonly rejectedDeadline = signal<string | null>(null);
  protected readonly windowClosed = computed(() => {
    this.now();
    const deadline = this.session()?.settings.schedule.startBeforeUtc;
    return !!deadline && (deadline === this.rejectedDeadline() || Date.parse(deadline) <= Date.now());
  });
  protected readonly results = computed(() => {
    // A reset or privacy event can invalidate a result while the page is refreshing.
    const page = !this.page.isLoading() ? this.session()?.roster : null;
    return page && 'gradedCount' in page.summary
      && (this.has(grants.ViewDetail) || this.has(grants.ViewDetailQuestions))
      ? page as SessionResults['roster'] : null;
  });
  protected readonly statuses: readonly [RefTestStatus, keyof SessionDetail['roster']['summary']][] = [
    ['PENDING_APPROVAL', 'pendingApproval'], ['REJECTED', 'rejected'], ['PENDING', 'pending'],
    ['IN_PROGRESS', 'inProgress'], ['COMPLETED', 'completed'], ['EXPIRED', 'expired'],
  ];

  protected readonly receipt = signal<SessionReceipt | null>(null);
  protected readonly retryPosition = signal<number | null>(null);
  private readonly refreshAfterWrite = signal(false);
  protected readonly notice = signal('');
  protected readonly editing = signal(false);
  protected readonly target = signal<RosterEntry | null>(null);
  protected readonly people = signal([blank()]);
  protected readonly participantFields = [
    { key: 'firstName', label: 'ref_tests.create.form.users.first_name' },
    { key: 'lastName', label: 'ref_tests.create.form.users.last_name' },
    { key: 'email', label: 'ref_tests.create.form.users.email' },
  ] as const;
  protected readonly fields = form(this.people);
  protected readonly duplicates = computed(() => duplicateMailboxes(this.people()));
  protected readonly invalid = computed(() => this.people().some(row => !validParticipant(row)));
  protected readonly attempted = signal(false);
  protected readonly reviewed = signal<Action | null>(null);
  protected readonly sending = signal(false);
  protected readonly uncertain = signal(false);
  private origin?: HTMLElement;

  constructor() {
    effect(() => {
      const { id, access } = this.context();
      untracked(() => {
        this.reset();
        this.scheduling.set(false);
        this.rejectedDeadline.set(null);
        this.sending.set(false);
        this.retryPosition.set(null);
        this.refreshAfterWrite.set(false);
        this.notice.set('');
        this.receipt.set(access ? this.data.takeReceipt(id) : null);
      });
    });
    let seen = this.data.invalidated();
    let wasOnline = this.online();
    effect(() => {
      const event = this.data.invalidated();
      if (wasOnline !== this.online()) {
        wasOnline = this.online();
        seen = event;
      }
      // Resource.reload() can decline during another read. Wait for any pre-write
      // snapshot to finish and then fetch the committed page and summary together.
      if ((!this.refreshAfterWrite() && event === seen) || !wasOnline ||
          this.page.isLoading() || this.sending()) return;
      seen = event;
      this.refreshAfterWrite.set(false);
      this.page.reload();
    });
    effect(() => {
      if (this.denied()) {
        this.reset();
        this.scheduling.set(false);
        this.rejectedDeadline.set(null);
        this.receipt.set(null);
        return;
      }
      const session = this.session();
      if (this.scheduling() && !this.canReschedule()) {
        this.scheduling.set(false);
        this.notice.set('changed');
      }
      if (!session || !this.editing() || this.sending() || this.uncertain()) return;
      const target = this.target();
      const action = this.reviewed();
      if (action && !this.policy()) {
        this.back();
        return;
      }
      if (target) {
        const current = session.roster.nodes.find(row => row.id === target.id);
        if (!current || current.version !== target.version || !this.eligible(current)) {
          this.close('unavailable');
        } else if (action?.kind === 'retry' && action.version !== session.version) {
          this.back();
          this.notice.set('changed');
        }
      } else if (session.rosterLockedAtUtc) {
        this.close('locked');
      } else if (action?.kind === 'add' && action.input.expectedVersion !== session.version) {
        this.back();
        this.notice.set('changed');
      }
    });
  }

  private has(grant: string): boolean {
    return this.permissions.hasPermission(grant);
  }

  protected percent(value: number | null): string {
    return value == null ? '—' : new Intl.NumberFormat(this.translate.getCurrentLang() ?? 'en', {
      style: 'percent', maximumFractionDigits: 2,
    }).format(value / 100);
  }

  protected expired(row: RosterEntry): boolean {
    this.now();
    return !row.retryExpiresAtUtc || Date.parse(row.retryExpiresAtUtc) <= Date.now();
  }

  protected eligible(row: RosterEntry): boolean {
    return !!row.failure && row.version != null && !this.expired(row)
      && (!row.retryBlockedUntilUtc || Date.parse(row.retryBlockedUntilUtc) <= Date.now());
  }

  protected turnPage(cursor: string | null): void {
    if (this.editing() || this.scheduling() || this.page.isLoading()) return;
    this.cursors.update(history => cursor ? [...history, cursor] : history.slice(0, -1));
    this.focus('h1');
  }

  protected reschedule(): void {
    if (!this.canReschedule() || this.page.isLoading() || this.editing()) return;
    this.notice.set('');
    this.scheduling.set(true);
  }

  protected scheduleSaved(): void {
    this.scheduling.set(false);
    this.refreshAfterWrite.set(true);
    this.data.invalidateSchedules();
  }

  protected refreshSchedule(): void {
    // Let the dialog discard its previous preview but keep the proposed dates for review.
    this.refreshAfterWrite.set(true);
  }

  protected begin(origin: HTMLElement, target: RosterEntry | null = null): void {
    const session = this.session();
    if (!session || !this.policy() || this.scheduling() || this.editing() || this.windowClosed()
      || (target ? !this.canRetry() || !this.eligible(target)
      : !this.canAdd() || session.rosterLockedAtUtc)) return;
    this.origin = origin;
    this.target.set(target);
    this.notice.set('');
    this.editing.set(true);
    this.focus('input');
  }

  protected addRow(): void {
    if (this.people().length >= 200 || this.target()) return;
    this.people.update(rows => [...rows, blank()]);
    this.focus('fieldset:last-of-type input');
  }

  protected removeRow(index: number): void {
    this.people.update(rows => rows.filter((_, i) => i !== index));
    this.focus(`#entry-firstName-${Math.min(index, this.people().length - 1)}`);
  }

  protected fieldError(field: typeof this.participantFields[number], value: string): string | null {
    if (!this.attempted()) return null;
    if (!value.trim()) return field.label + '_required';
    if (!validSessionText(value)) return 'examReview.invalid';
    if (field.key === 'email' && !/^[^\s@]+@[^\s@]+$/.test(value.trim())) {
      return 'ref_tests.create.form.users.email_invalid';
    }
    return null;
  }

  protected review(): void {
    const session = this.session();
    if (!session || !this.policy() || this.reviewed() || this.sending() || this.windowClosed()) return;
    this.attempted.set(true);
    if (this.invalid()) {
      this.focus('fieldset input[aria-invalid="true"]');
      return;
    }
    const base = { sessionId: session.id, requestId: crypto.randomUUID() };
    const target = this.target();
    const rows = this.people().map(p => ({
      firstName: p.firstName.trim(), lastName: p.lastName.trim(), email: p.email.trim(),
    }));
    if (target && this.canRetry() && target.version != null && this.eligible(target)) {
      this.reviewed.set({ kind: 'retry', version: session.version, input: { ...base,
        rows: [{ ...rows[0], entryId: target.id, expectedVersion: target.version }] } });
    } else if (!target && this.canAdd() && !session.rosterLockedAtUtc) {
      this.reviewed.set({ kind: 'add', input: { ...base, expectedVersion: session.version,
        rows: rows.map(row => ({ ...row, rowKey: crypto.randomUUID() })) } });
    }
    this.notice.set('');
    this.focus('[data-editor]');
  }

  protected back(): void {
    this.reviewed.set(null);
    this.focus('input');
  }

  protected async confirm(): Promise<void> {
    const action = this.reviewed();
    if (!action || this.sending() || !this.online() || this.denied()) return;
    // Unknown outcomes must still be replayable with the original keys after the cutoff.
    if (!this.uncertain() && (this.windowClosed() || !this.policy())) return;
    const context = this.context();
    const deadline = this.session()?.settings.schedule.startBeforeUtc ?? null;
    this.sending.set(true);
    this.notice.set('');
    try {
      const receipt = await (action.kind === 'add' ? this.data.add(action.input) : this.data.retry(action.input));
      if (context !== this.context() || this.denied()) return;
      this.retryPosition.set(this.target()?.position ?? null);
      this.receipt.set(receipt);
      this.close();
    } catch (error) {
      if (context !== this.context()) return;
      const code = error instanceof Error ? error.message : '';
      switch (code) {
        case 'EXAM_SESSION_DENIED': this.close('denied'); break;
        case 'EXAM_SESSION_LOCKED': this.close('locked'); break;
        case 'EXAM_SESSION_RETRY_UNAVAILABLE': this.close('unavailable'); break;
        case 'EXAM_SESSION_WINDOW_CLOSED':
          this.rejectedDeadline.set(deadline);
          this.uncertain.set(false);
          this.back();
          break;
        case 'REFTEST_SCORING_STALE':
        case 'REFTEST_SCORING_FORBIDDEN':
        case 'REFTEST_SCORING_INVALID':
          this.uncertain.set(false);
          this.back();
          this.notice.set(code === 'REFTEST_SCORING_STALE' ? 'scoring.stale'
            : code === 'REFTEST_SCORING_FORBIDDEN' ? 'scoring.forbidden' : 'scoring.invalid');
          break;
        case 'REFTEST_SCHEDULE_INVALID':
        case 'EXAM_SESSION_INVALID':
        case 'EXAM_SESSION_STALE':
          this.uncertain.set(false);
          this.back();
          this.notice.set(code === 'EXAM_SESSION_STALE' ? 'changed' : 'invalid');
          break;
        default:
          // Freeze exactly this review until the server confirms the original outcome.
          this.uncertain.set(true);
          this.notice.set('uncertain');
          this.focus('[data-editor]');
      }
    } finally {
      if (context === this.context()) {
        this.sending.set(false);
        this.refreshAfterWrite.set(true);
      }
    }
  }

  protected close(message = ''): void {
    const origin = this.origin;
    this.reset();
    this.notice.set(message);
    afterNextRender(() => {
      if (origin?.isConnected && !origin.matches(':disabled') && !origin.closest('[hidden], [inert], [aria-hidden="true"]')
          && origin.checkVisibility?.({ checkOpacity: true, checkVisibilityCSS: true }) !== false) {
        origin.focus();
        if (origin.ownerDocument.activeElement === origin) return;
      }
      this.host.nativeElement.querySelector('h1')?.focus();
    }, { injector: this.injector });
  }

  private reset(): void {
    this.editing.set(false);
    this.people.set([blank()]);
    this.target.set(null);
    this.reviewed.set(null);
    this.attempted.set(false);
    this.uncertain.set(false);
    this.origin = undefined;
  }

  private focus(selector: string): void {
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus(),
      { injector: this.injector });
  }
}

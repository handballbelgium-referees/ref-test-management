import {
  afterNextRender, Component, computed, DestroyRef, effect, ElementRef, inject, Injector,
  signal, untracked,
} from '@angular/core';
import { form, FormField } from '@angular/forms/signals';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { fromEvent, map, of, Subject, takeUntil, tap, timer } from 'rxjs';
import {
  AddExamSessionEntriesInput, RefTestStatus, RetryExamSessionEntriesInput,
} from '../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { ScoringSettings } from '../ref-tests/create/components/scoring-settings/scoring-settings';
import { validScoringDefaults } from '../ref-tests/create/scoring-draft';
import { RescheduleDialog } from '../ref-tests/detail/components/ref-test-detail-tab/components/dialogs/reschedule-dialog/reschedule-dialog';
import { ScheduleSummary } from '../ref-tests/detail/components/ref-test-detail-tab/components/timeline-card/timeline-card';
import type { RefTestDisplayItem } from '../ref-tests/list/components/ref-test-display/ref-test-display';
import { RefTestMobileList } from '../ref-tests/list/components/ref-test-mobile-list/ref-test-mobile-list';
import { RefTestTable } from '../ref-tests/list/components/ref-test-table/ref-test-table';
import { Banner } from '../shared/components/banner/banner';
import { LocalizedDate } from '../shared/pipes/localized-date';
import {
  ExamSessionData, RosterEntry, SessionDetail, SessionReceipt, SessionResults,
} from './exam-session-data';
import { SessionPaging, sessionPaging } from './exam-session-paging';
import { duplicateMailboxes, validParticipant, validSessionText } from './exam-session-review';
import { PublicationSettings } from '../ref-tests/create/components/publication-settings/publication-settings';
import { PublicationPanel } from '../ref-tests/detail/components/publication-panel/publication-panel';

type Action = { kind: 'add'; input: AddExamSessionEntriesInput }
  | { kind: 'retry'; version: number; input: RetryExamSessionEntriesInput };
const blank = () => ({ firstName: '', lastName: '', email: '' });
const grants = Permissions.RefTests;

@Component({
  imports: [
    SessionPaging, Banner, FormField, LocalizedDate, RescheduleDialog, RouterLink,
    ScheduleSummary, RefTestTable, RefTestMobileList, ScoringSettings, TranslatePipe,
    PublicationSettings, PublicationPanel,
  ],
  selector: 'app-exam-session-detail',
  templateUrl: './exam-session-detail.html',
})
export class ExamSessionDetail {
  private readonly data = inject(ExamSessionData);
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  private readonly translate = inject(TranslateService);
  private readonly injector = inject(Injector);
  private readonly destroy = inject(DestroyRef);
  private readonly stop = new Subject<void>();
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly params = toSignal(inject(ActivatedRoute).paramMap, { requireSync: true });
  private readonly id = computed(() => this.params().get('id') ?? '');
  private readonly now = toSignal(timer(0, 1000).pipe(takeUntil(this.stop)), { initialValue: 0 });
  private readonly access = computed(() => ExamSessionAccess.detail.every(p => this.has(p))
    ? this.data.viewerKey() : '');
  private readonly context = computed(() => ({ id: this.id(), access: this.access() }));
  // A new projection may discard scores without discarding a still-authorized edit.
  private readonly projection = computed(() => [
    this.has(grants.ViewDetail), this.has(grants.ViewDetailQuestions), this.has(grants.RescheduleExamSession),
  ].join('|'));
  // The shell shields a disconnected viewer. Keep the mounted editor and page
  // while locked so a network event cannot discard the proposed changes.
  protected readonly online = computed(() => this.data.online() || this.data.staff?.locked() === true);
  protected readonly manualUpdates = this.data.manualUpdates;
  protected readonly canList = computed(() => this.has(grants.ViewExamSessions));
  protected readonly canOpen = computed(() => this.has(grants.ViewDetail));
  protected readonly canApprove = computed(() => this.has(grants.Approve));
  protected readonly canAdd = computed(() => this.has(grants.Create) && this.has(grants.AddExamSessionEntries)
    && this.features.has('AddSessionEntries') && (this.canApprove() || this.features.has('SubmitForApproval')));
  protected readonly canRetry = computed(() => this.has(grants.Create) && this.has(grants.RetryExamSessionEntries));
  protected readonly paging = sessionPaging(
    computed(() => this.access() && this.id()
      ? { ...this.context(), projection: this.projection() } : undefined), this.online,
    ({ id }, after) => this.data.detail(id, after),
  );
  protected readonly page = this.paging.pages;
  protected readonly denied = computed(() =>
    !this.access() || this.page.error()?.message === 'EXAM_SESSION_DENIED');
  protected readonly session = computed(() => this.page.hasValue() ? this.page.value().page : null);
  protected readonly publication = computed(() => {
    const current = this.session();
    return this.has(grants.ViewDetail) && current && 'publication' in current
      ? (current as SessionResults).publication : null;
  });
  protected readonly policy = computed(() => {
    const policy = this.session()?.settings.scoringPolicy;
    return validScoringDefaults(policy) && policy.origin && policy.frozenAtUtc && policy.version === 1
      ? policy : null;
  });
  protected readonly canReschedule = computed(() => this.has(grants.RescheduleExamSession)
    && this.features.has('MoveSessionWindow') && this.session()?.canReschedule === true && !this.session()?.rosterLockedAtUtc);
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
  // Match Tailwind md. One layout owns each retry button and its accessible description.
  private readonly compact = this.host.nativeElement.ownerDocument.defaultView?.matchMedia?.('(width < 768px)');
  protected readonly mobile = toSignal(this.compact
    ? fromEvent<MediaQueryListEvent>(this.compact, 'change').pipe(
        takeUntil(this.stop),
        tap(() => this.retainRosterFocus()),
        map(event => event.matches),
      )
    : of(false), { initialValue: this.compact?.matches ?? false });
  protected readonly columns = computed(() => {
    const columns = new Set(['participant', 'submission', 'status']);
    if (this.results()) columns.add('score');
    return columns;
  });
  protected readonly entries = computed(() => {
    const grades = this.results();
    return this.session()?.roster.nodes.map<RefTestDisplayItem>((entry, index) => {
      const status = entry.excluded ? null : entry.status;
      const score = status === 'COMPLETED' ? grades?.nodes[index] : null;
      return {
        id: entry.id, status,
        name: entry.excluded ? null : entry.name,
        email: entry.excluded ? null : entry.email,
        submission: {
          index, position: entry.position, submittedAtUtc: entry.submittedAtUtc,
          refTestId: status && entry.name && this.canOpen() ? entry.refTestId : null,
          excluded: entry.excluded,
          statusKey: entry.excluded ? 'examDetail.excluded' : entry.failure ? 'examDetail.' + entry.failure : null,
        },
        percentage: score?.percentage, scoringOutcome: score?.scoringOutcome,
        questionScore: score?.questionScore, answerScore: score?.answerScore, answerTotal: score?.answerTotal,
      };
    }) ?? [];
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
  protected readonly additionBlocked = computed(() =>
    this.editing() && !this.target() && !this.uncertain() && !this.sending() && !this.canAdd()
      ? this.features.status() === 'ready' ? 'featureDisabled' : 'settingsUnavailable'
      : '');
  private origin?: HTMLElement;

  constructor() {
    if (this.data.staff) {
      this.destroy.onDestroy(this.data.staff.onSuspend(() => {
        // Abort a background reload before its cancelled result can replace
        // the existing editor with an error. Verified return reloads once.
        if (this.page.isLoading() && this.page.hasValue() && !this.paging.appending()) {
          this.page.set(this.page.value());
        }
      }));
      this.destroy.onDestroy(this.data.staff.onRetire(() => {
        this.stop.next();
        this.page.destroy();
        this.resetView(null);
      }));
    }
    effect(() => {
      const { id, access } = this.context();
      untracked(() => this.resetView(access ? this.data.takeReceipt(id) : null));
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
      if ((!this.refreshAfterWrite() && event === seen) || !wasOnline || !this.access() ||
          this.page.isLoading() || this.sending()) return;
      seen = event;
      this.refreshAfterWrite.set(false);
      this.page.reload();
    });
    effect(() => {
      if (this.editing() && !this.mayEditRoster()) {
        this.resetView(null);
        return;
      }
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
        this.notice.set(this.features.has('MoveSessionWindow') ? 'changed' : 'scheduleUnavailable');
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

  private mayEditRoster(): boolean {
    return this.has(grants.Create) &&
      this.has(this.target() ? grants.RetryExamSessionEntries : grants.AddExamSessionEntries);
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

  protected loadMore(): void {
    if (this.editing() || this.scheduling() || this.sending()) return;
    this.paging.loadMore();
  }

  protected reschedule(): void {
    if (!this.canReschedule() || this.page.isLoading() || this.editing()) return;
    this.notice.set('');
    this.scheduling.set(true);
  }

  protected scheduleSaved(): void {
    if (this.destroy.destroyed || this.data.staff?.locked()) return;
    this.scheduling.set(false);
    this.refreshAfterWrite.set(true);
    this.data.invalidateSchedules();
  }

  protected refreshSchedule(): void {
    if (this.destroy.destroyed || this.data.staff?.locked()) return;
    // Let the dialog discard its previous preview but keep the proposed dates for review.
    this.refreshAfterWrite.set(true);
  }

  protected begin(origin: HTMLElement, target: RosterEntry | null = null): void {
    const session = this.session();
    if (!session || !this.policy() || this.scheduling() || this.paging.appending() || this.editing() || this.windowClosed()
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
    if (!session || !this.policy() || this.reviewed() || this.sending() || this.windowClosed()
      || this.additionBlocked()) return;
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
    if (!action || !this.mayEditRoster() || this.data.staff?.locked() || this.sending() || !this.online() || this.denied()) return;
    // Unknown outcomes must still be replayable with the original keys after the cutoff.
    if (!this.uncertain() && (this.windowClosed() || !this.policy() || this.additionBlocked())) return;
    const context = this.context();
    const lifetime = this.data.staff?.lifetime;
    const current = () => !this.destroy.destroyed && context === this.context() && !lifetime?.aborted
      && this.reviewed() === action && this.mayEditRoster();
    const deadline = this.session()?.settings.schedule.startBeforeUtc ?? null;
    this.sending.set(true);
    this.notice.set('');
    try {
      const receipt = await (action.kind === 'add'
        ? this.data.add(action.input, this.uncertain()) : this.data.retry(action.input));
      if (!current() || this.denied()) return;
      this.retryPosition.set(this.target()?.position ?? null);
      this.receipt.set(receipt);
      this.close();
    } catch (error) {
      if (!current()) return;
      const code = error instanceof Error ? error.message : '';
      switch (code) {
        case 'EXAM_SESSION_DENIED': this.close('denied'); break;
        case 'EXAM_SESSION_LOCKED': this.close('locked'); break;
        case 'EXAM_SESSION_RETRY_UNAVAILABLE': this.close('unavailable'); break;
        case 'FEATURE_DISABLED':
        case 'SETTINGS_UNAVAILABLE':
          this.uncertain.set(false);
          this.back();
          this.notice.set(code === 'FEATURE_DISABLED' ? 'featureDisabled' : 'settingsUnavailable');
          break;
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
        case 'EXAM_SESSION_CHANGED':
        case 'EXAM_SESSION_STALE':
          this.uncertain.set(false);
          this.back();
          this.notice.set(code === 'EXAM_SESSION_STALE' || code === 'EXAM_SESSION_CHANGED' ? 'changed' : 'invalid');
          break;
        default:
          // Freeze exactly this review until the server confirms the original outcome.
          this.uncertain.set(true);
          this.notice.set('uncertain');
          this.focus('[data-editor]');
      }
    } finally {
      if (!this.destroy.destroyed && context === this.context() && this.sending()) {
        this.sending.set(false);
        // A verified return already reconciles the roster. Preserve the request
        // keys if transmission may have started, without replaying the command.
        if (lifetime?.aborted) this.uncertain.set(this.data.staff.notice() !== 'notSent');
        else this.refreshAfterWrite.set(true);
      }
    }
  }

  protected close(message = ''): void {
    const trigger = this.origin;
    this.reset();
    this.notice.set(message);
    this.afterRender(() => {
      // A breakpoint change while editing can replace the original row with a card.
      const origin = trigger?.id && !trigger.isConnected
        ? this.host.nativeElement.ownerDocument.getElementById(trigger.id) : trigger;
      if (origin?.isConnected && !origin.matches(':disabled') && !origin.closest('[hidden], [inert], [aria-hidden="true"]')
          && origin.checkVisibility?.({ checkOpacity: true, checkVisibilityCSS: true }) !== false) {
        origin.focus();
        if (origin.ownerDocument.activeElement === origin) return;
      }
      this.host.nativeElement.querySelector('h1')?.focus();
    });
  }

  private resetView(receipt: SessionReceipt | null): void {
    this.reset();
    this.scheduling.set(false);
    this.rejectedDeadline.set(null);
    this.sending.set(false);
    this.retryPosition.set(null);
    this.refreshAfterWrite.set(false);
    this.notice.set('');
    this.receipt.set(receipt);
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

  private retainRosterFocus(): void {
    const doc = this.host.nativeElement.ownerDocument;
    const active = doc.activeElement;
    if (!active?.id || !active.closest('section[aria-labelledby="roster"], section[aria-labelledby="editor"]')) return;
    this.afterRender(() => {
      if (!active.isConnected && doc.activeElement === doc.body) {
        doc.getElementById(active.id)?.focus();
      } else if (active === doc.activeElement) {
        // The editor survives the switch, but its focused field may move below the fold.
        active.scrollIntoView?.({ block: 'nearest', behavior: 'instant' });
      }
    });
  }

  private focus(selector: string): void {
    this.afterRender(() => this.host.nativeElement.querySelector<HTMLElement>(selector)?.focus());
  }

  private afterRender(action: () => void): void {
    const lifetime = this.data.staff?.lifetime;
    afterNextRender(() => {
      if (!this.destroy.destroyed && !lifetime?.aborted && !this.data.staff?.locked()) action();
    }, { injector: this.injector });
  }
}

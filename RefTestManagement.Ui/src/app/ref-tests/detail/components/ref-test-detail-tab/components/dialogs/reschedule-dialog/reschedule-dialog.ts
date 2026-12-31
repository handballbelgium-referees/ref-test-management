import {
  afterRenderEffect, Component, computed, DestroyRef, DOCUMENT, effect, ElementRef, inject, input, OnChanges, output,
  linkedSignal, signal, SimpleChanges, viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { featureErrorKey, refTestAccessDenied } from '../../../../../../services/ref-test-data';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { filter, map, take } from 'rxjs';
import {
  RefTestScheduleInput, RescheduleExamSessionGQL, RescheduleRefTestGQL, ScheduleChangeFragment,
} from '../../../../../../../../../graphql/generated';
import { PermissionsService } from '../../../../../../../auth/services/permissions';
import { Banner } from '../../../../../../../services/banner';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import { ExamSchedule } from '../../../../../../../shared/components/exam-schedule/exam-schedule';
import {
  resolveSchedule, scheduleDraft, StaffSchedule,
} from '../../../../../../../shared/components/exam-schedule/schedule-time';
import { ScheduleSummary } from '../../timeline-card/timeline-card';

@Component({
  selector: 'app-reschedule-dialog',
  imports: [Dialog, ExamSchedule, ScheduleSummary, TranslatePipe],
  templateUrl: './reschedule-dialog.html',
})
export class RescheduleDialog implements OnChanges {
  private readonly features = inject(FeatureCapabilities);
  private readonly individualMutation = inject(RescheduleRefTestGQL);
  private readonly sessionMutation = inject(RescheduleExamSessionGQL);
  private readonly permissions = inject(PermissionsService);
  private readonly banner = inject(Banner);
  private readonly translate = inject(TranslateService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly notice = viewChild<ElementRef<HTMLElement>>('notice');
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');

  readonly show = input.required<boolean>();
  readonly targetId = input.required<string>();
  readonly version = input.required<number>();
  readonly schedule = input.required<StaffSchedule>();
  readonly durationMinutes = input.required<number>();
  readonly session = input(false);
  readonly cancel = output<void>();
  readonly saved = output<void>();
  readonly refresh = output<void>();

  protected readonly draft = signal(scheduleDraft());
  protected readonly mayAutomate = computed(() => this.schedule().mode !== 'DISABLED' ||
    (this.features.has('ChangeNotifications') && this.features.has('NewAutoInvitations')));
  protected readonly allowed = computed(() => this.features.has(this.session() ? 'MoveSessionWindow' : 'MoveAttemptWindow') &&
    (this.draft().mode === 'DISABLED' || this.mayAutomate()));
  protected readonly review = signal<{ change: ScheduleChangeFragment; schedule: RefTestScheduleInput } | null>(null);
  protected readonly acknowledged = linkedSignal({ source: this.review, computation: () => false });
  protected readonly error = signal('');
  protected readonly busy = signal(false);
  private revision = 0;

  constructor() {
    const body = inject(DOCUMENT).body;
    effect(onCleanup => {
      if (!this.show()) return;
      const overflow = body.style.overflow;
      body.style.overflow = 'hidden';
      onCleanup(() => { body.style.overflow = overflow; });
    });

    effect(() => {
      if (this.show() && !this.allowed()) {
        this.revision++;
        this.review.set(null);
        this.error.set('featureAccess.unavailable');
      }
    });

    // When the editor is replaced, move focus into the review or its delivered-link warning.
    afterRenderEffect(() => this.notice()?.nativeElement.focus());
  }

  ngOnChanges(changes: SimpleChanges): void {
    if (changes['show'] || changes['targetId'] || changes['session']) {
      this.revision++;
      this.review.set(null);
      this.busy.set(false);
      this.error.set('');
      if (this.show()) this.draft.set(scheduleDraft(this.schedule()));
    } else if (this.show() && (changes['version'] || changes['durationMinutes'] ||
      (changes['schedule'] && JSON.stringify(changes['schedule'].previousValue) !== JSON.stringify(this.schedule())))) {
      // A refetch can replace the object without changing the window. Keep the entered values.
      this.revision++;
      this.review.set(null);
      this.error.set('scheduleEdit.stale');
    }
  }

  // These programmatic focus targets precede the first tabbable control in appDialog.
  protected wrapFocus(event: Event, primary: HTMLButtonElement): void {
    event.preventDefault();
    event.stopPropagation();
    const last = primary.disabled ? primary.parentElement?.querySelectorAll<HTMLButtonElement>('button:enabled') : null;
    (last?.item(last.length - 1) ?? primary).focus();
  }

  protected edit(): void {
    this.review.set(null);
    this.heading()?.nativeElement.focus();
  }

  protected submit(): void {
    if (!this.show() || this.busy() || !this.allowed()) return;
    const reviewed = this.review();
    if (reviewed?.change.reopeningRequired && !this.acknowledged()) return;
    const schedule = reviewed?.schedule ?? resolveSchedule(this.draft(), this.schedule().opensAtUtc);
    if (!schedule) {
      this.error.set('examSchedule.invalid');
      return;
    }

    // Only the second request may carry a fingerprint. Always replay the exact reviewed input.
    const input = {
      id: this.targetId(), expectedVersion: this.version(), schedule,
      ...(reviewed && { previewFingerprint: reviewed.change.previewFingerprint }),
      ...(reviewed?.change.reopeningRequired && { acknowledgeReopening: true }),
    };
    const options = { variables: { input }, fetchPolicy: 'no-cache' as const };
    const revision = this.revision;
    this.error.set('');
    this.busy.set(true);
    const request = this.session()
      ? this.sessionMutation.mutate(options).pipe(
          filter(r => !r.loading), map(r => r.data?.rescheduleExamSession?.scheduleChangePayload))
      : this.individualMutation.mutate(options).pipe(
          filter(r => !r.loading), map(r => r.data?.rescheduleRefTest?.scheduleChangePayload));

    request.pipe(take(1), takeUntilDestroyed(this.destroyRef)).subscribe({
      next: change => {
        this.busy.set(false);
        if (reviewed && change?.applied) {
          this.review.set(null);
          if (change.refreshFailed) this.banner.warning(this.translate.instant('scheduleEdit.refreshFailed'));
          else this.banner.success(this.translate.instant('scheduleEdit.saved'));
          this.saved.emit();
          return;
        }
        if (revision !== this.revision) return;
        if (!change || change.errorCode) {
          this.fail(change?.errorCode);
        } else if (reviewed) {
          this.fail('UNCHANGED');
        } else if (change.previewFingerprint && change.previous && change.proposed) {
          this.review.set({ change, schedule });
        } else {
          this.fail();
        }
      },
      error: (error: unknown) => {
        this.busy.set(false);
        if (revision !== this.revision) return;
        this.fail(refTestAccessDenied(error) ? 'REFTEST_SCHEDULE_FORBIDDEN' :
          featureErrorKey(error) ? 'FEATURE_DISABLED' : undefined);
      },
    });
  }

  private fail(code?: string | null): void {
    this.review.set(null);
    switch (code) {
      case 'FEATURE_DISABLED':
      case 'SETTINGS_UNAVAILABLE':
        this.error.set('featureAccess.unavailable');
        break;
      case 'REFTEST_SCHEDULE_FORBIDDEN':
        this.permissions.refresh();
        this.banner.error(this.translate.instant('scheduleEdit.forbidden'));
        this.cancel.emit();
        this.refresh.emit();
        break;
      case 'REFTEST_REOPEN_REQUIRED':
      case 'REFTEST_SCHEDULE_STALE':
      case 'REFTEST_SCHEDULE_CONFLICT':
        this.error.set('scheduleEdit.stale');
        this.refresh.emit();
        break;
      case 'REFTEST_SCHEDULE_CLOSED':
        this.error.set('scheduleEdit.closed');
        this.refresh.emit();
        break;
      case 'REFTEST_SCHEDULE_BUSY': this.error.set('scheduleEdit.busy'); break;
      case 'REFTEST_SCHEDULE_REPAIR_REQUIRED': this.error.set('scheduleEdit.repair'); break;
      case 'REFTEST_SCHEDULE_INVALID': this.error.set('examSchedule.invalid'); break;
      case 'UNCHANGED': this.error.set('scheduleEdit.unchanged'); break;
      default: this.error.set('scheduleEdit.failed');
    }
  }
}

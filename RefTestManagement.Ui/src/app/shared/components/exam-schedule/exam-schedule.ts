import { Component, computed, inject, input, model } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { DatetimePicker } from '../datetime-picker/datetime-picker';
import {
  formatScheduleTime,
  requiresExplicitOpening,
  ScheduleDraft,
  schedulePreview,
  ScheduleTimeField,
} from './schedule-time';

@Component({
  selector: 'app-exam-schedule',
  imports: [TranslatePipe, DatetimePicker],
  templateUrl: './exam-schedule.html',
})
export class ExamSchedule {
  readonly draft = model.required<ScheduleDraft>();
  readonly durationMinutes = input.required<number>();
  readonly currentOpening = input<string | null>(null);
  readonly disabled = input(false);
  readonly readOnly = input(false);
  // Existing exam corrections retain their own authorization. Creation supplies its
  // independent controls for changing the window and enrolling in automatic invitations.
  readonly customWindows = input(true);
  readonly automaticInvitations = input(true);

  private readonly translate = inject(TranslateService);
  protected readonly openingRequired = computed(() => requiresExplicitOpening(this.draft()));
  protected readonly preview = computed(() => schedulePreview(this.draft(), this.currentOpening()));
  protected readonly summary = computed(() => {
    const { opening, deadline, invitation } = this.preview();
    const locale = this.translate.currentLang() || 'en';
    return {
      opening: formatScheduleTime(opening, locale),
      deadline: formatScheduleTime(deadline, locale),
      invitation: formatScheduleTime(invitation, locale),
    };
  });

  protected readonly modes = computed<ScheduleDraft['mode'][]>(() =>
    this.customWindows()
      ? ['DISABLED', 'AS_SOON_AS_ELIGIBLE', 'AT_OPENING', 'SCHEDULED']
      : ['DISABLED', 'AS_SOON_AS_ELIGIBLE']);
  protected readonly units = ['days', 'hours', 'minutes', 'seconds'] as const;
  protected readonly fields = computed<ScheduleTimeField[]>(() => {
    const fields: ScheduleTimeField[] = [];
    if (this.automaticInvitations()) fields.push('invitationAt');
    if (this.customWindows()) fields.push('opensAt', 'startBefore');
    return fields;
  });
  protected readonly errors = computed(() => new Map(
    this.preview().errors.map(error => [error.field, error.reason]),
  ));

  protected change(patch: Partial<ScheduleDraft>): void {
    if (this.disabled() || this.readOnly() || !this.customWindows() && !patch.mode) return;
    this.draft.update(draft => {
      const next = { ...draft, ...patch };
      if (requiresExplicitOpening(next)) next.immediate = false;
      return next;
    });
  }

  protected setMode(mode: string): void {
    if (!this.automaticInvitations()) return;
    const selected = this.modes().find(value => value === mode);
    if (selected) this.change({ mode: selected });
  }

  protected setTime(field: ScheduleTimeField, wall: string): void {
    this.change({ [field]: wall, [field + 'Offset']: '' });
  }

  protected setOffset(field: ScheduleTimeField, offset: string): void {
    this.change({ [field + 'Offset']: offset });
  }

  protected selectedOffset(field: ScheduleTimeField): string {
    return this.draft()[`${field}Offset`];
  }

  protected setUnit(unit: typeof this.units[number], value: number): void {
    this.change({ [unit]: value, defaultValiditySeconds: null });
  }
}

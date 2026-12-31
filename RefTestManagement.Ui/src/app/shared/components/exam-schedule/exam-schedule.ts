import { Component, computed, inject, input, model } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { DatetimePicker } from '../datetime-picker/datetime-picker';
import {
  formatScheduleTime,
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

  private readonly translate = inject(TranslateService);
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

  protected readonly modes: ScheduleDraft['mode'][] = [
    'DISABLED', 'AS_SOON_AS_ELIGIBLE', 'AT_OPENING', 'SCHEDULED',
  ];
  protected readonly units = ['days', 'hours', 'minutes', 'seconds'] as const;
  protected readonly fields: readonly ScheduleTimeField[] = ['invitationAt', 'opensAt', 'startBefore'];
  protected readonly errors = computed(() => new Map(
    this.preview().errors.map(error => [error.field, error.reason]),
  ));

  protected change(patch: Partial<ScheduleDraft>): void {
    this.draft.update(draft => ({ ...draft, ...patch }));
  }

  protected setMode(mode: string): void {
    const selected = this.modes.find(value => value === mode);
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

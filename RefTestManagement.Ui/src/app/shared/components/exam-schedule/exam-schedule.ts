import { Component, computed, inject, input, model } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  formatScheduleTime,
  ScheduleDraft,
  schedulePreview,
  ScheduleTimeField,
} from './schedule-time';

@Component({
  selector: 'app-exam-schedule',
  imports: [TranslatePipe],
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
    const zone = this.draft().timeZoneId;
    return {
      opening: formatScheduleTime(opening, zone, locale),
      deadline: formatScheduleTime(deadline, zone, locale),
      invitation: formatScheduleTime(invitation, zone, locale),
    };
  });

  protected readonly modes: ScheduleDraft['mode'][] = [
    'DISABLED', 'AS_SOON_AS_ELIGIBLE', 'AT_OPENING', 'SCHEDULED',
  ];
  protected readonly units = ['days', 'hours', 'minutes', 'seconds'] as const;
  private readonly timeZone = computed(() => this.draft().timeZoneId);
  protected readonly zones = computed(() => {
    const zones = Intl.supportedValuesOf('timeZone');
    return [...new Set(['UTC', ...zones, this.timeZone()])];
  });
  protected readonly fields = computed(() => {
    const { immediate, fixed, mode } = this.draft();
    const fields: ScheduleTimeField[] = [];
    if (!immediate) fields.push('opensAt');
    if (fixed) fields.push('startBefore');
    if (mode === 'SCHEDULED') fields.push('invitationAt');
    return fields;
  });

  protected change(patch: Partial<ScheduleDraft>): void {
    this.draft.update(draft => ({ ...draft, ...patch }));
  }

  protected setZone(timeZoneId: string): void {
    this.change({ timeZoneId, opensAtOffset: '', startBeforeOffset: '', invitationAtOffset: '' });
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
    this.change({ [unit]: value });
  }
}

import { Component, inject, input, output } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { RefTestStatus } from '../../../../../../../../graphql/generated';
import { HasPermission } from '../../../../../../auth/directives/has-permission.directive';
import { Permissions } from '../../../../../../auth/models/permissions';
import { formatScheduleTime, StaffSchedule } from '../../../../../../shared/components/exam-schedule/schedule-time';
import { LocalizedDate } from '../../../../../../shared/pipes/localized-date';

/** Render the actual instants returned by the server, including historical windows. */
@Component({
  selector: 'app-schedule-summary',
  imports: [TranslatePipe],
  template: `
    @let window = schedule();
    <dl class="space-y-3 text-sm text-neutral-900 wrap-anywhere">
      <div>
        <dt class="font-medium text-neutral-600">{{ 'examSchedule.automatic' | translate }}</dt>
        <dd>{{ 'examSchedule.' + window.mode | translate }}</dd>
        @if (window.invitationAtUtc) {
          <dd><time [attr.datetime]="window.invitationAtUtc">{{ time(window.invitationAtUtc) }}</time></dd>
        }
      </div>
      <div>
        <dt class="font-medium text-neutral-600">{{ 'examSchedule.opensAt' | translate }}</dt>
        <dd><time [attr.datetime]="window.opensAtUtc">{{ time(window.opensAtUtc) }}</time></dd>
      </div>
      <div>
        <dt class="font-medium text-neutral-600">{{ 'examSchedule.startBefore' | translate }}</dt>
        <dd><time [attr.datetime]="window.startBeforeUtc">{{ time(window.startBeforeUtc) }}</time></dd>
      </div>
    </dl>
  `,
})
export class ScheduleSummary {
  private readonly translate = inject(TranslateService);
  readonly schedule = input.required<StaffSchedule>();

  protected time(instant: string): string {
    return formatScheduleTime(instant, this.translate.currentLang() ?? 'en');
  }
}

@Component({
  selector: 'app-timeline-card',
  imports: [TranslatePipe, LocalizedDate, HasPermission, ScheduleSummary],
  templateUrl: './timeline-card.html',
  host: { class: 'block' },
})
export class TimelineCard {
  readonly scheduledAt = input<string | undefined>(undefined);
  readonly schedule = input<StaffSchedule | null>();
  readonly canReschedule = input(false);
  readonly canExtend = input(false);
  readonly startedAt = input<string | undefined>(undefined);
  readonly completedAt = input<string | undefined>(undefined);
  readonly status = input.required<RefTestStatus>();
  readonly isAnonymized = input<boolean>(false);
  protected readonly Permissions = Permissions;

  protected readonly extendTime = output<void>();
  protected readonly reschedule = output<void>();
}

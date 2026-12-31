import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { IsolatedBannerManager } from '../../../../../services/banner';
import { Banner } from '../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../shared/components/dialog/dialog';
import { formatScheduleTime, StaffSchedule } from '../../../../../shared/components/exam-schedule/schedule-time';

interface IRefTestInfo {
  id: string;
  name: string;
  email: string;
  scheduledAt: string | null;
  schedule: StaffSchedule | null;
}

@Component({
  selector: 'app-approve-ref-tests-dialog',
  imports: [TranslatePipe, Banner, Dialog],
  templateUrl: './approve-ref-tests-dialog.html',
  host: {
    class: 'host',
  },
})
export class ApproveRefTestsDialog {
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly refTests = input.required<IRefTestInfo[]>();
  readonly bannerManager = input.required<IsolatedBannerManager>();

  protected readonly confirm = output<void>();
  protected readonly cancel = output<void>();
  private readonly translate = inject(TranslateService);
  private readonly now = signal(Date.now());

  private readonly deadlines = computed(() => {
    if (!this.show()) return [];
    const locale = this.translate.currentLang() || 'en';
    return this.refTests().map(({ id, name, email, schedule, scheduledAt }) => {
      // Legacy unscheduled attempts take their first start interval from approval.
      if (!scheduledAt || !schedule) return { id, name, email, deadline: '', cutoff: Infinity };
      return {
        id, name, email,
        deadline: formatScheduleTime(schedule.startBeforeUtc, locale),
        cutoff: Date.parse(schedule.startBeforeUtc),
      };
    });
  });
  protected readonly rows = computed(() =>
    this.deadlines().map((row) => ({ ...row, closed: row.cutoff <= this.now() })),
  );
  protected readonly allClosed = computed(() => this.rows().every((row) => row.closed));

  constructor() {
    effect((onCleanup) => {
      if (!this.show()) return;
      this.now.set(Date.now());
      const overflow = document.body.style.overflow;
      document.body.style.overflow = 'hidden';
      const ticker = setInterval(() => this.now.set(Date.now()), 1000);
      onCleanup(() => {
        clearInterval(ticker);
        document.body.style.overflow = overflow;
      });
    });
  }
}

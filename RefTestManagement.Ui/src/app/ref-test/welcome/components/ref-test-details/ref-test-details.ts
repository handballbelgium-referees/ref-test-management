import { Component, computed, inject, input } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { GetRefTestByTokenQuery } from '../../../../../../graphql/generated';
import { formatScheduleTime } from '../../../../shared/components/exam-schedule/schedule-time';

type RefTest = Extract<GetRefTestByTokenQuery['refTestByToken'], { __typename: 'ParticipantRefTest' }>;

@Component({
  selector: 'app-ref-test-details',
  imports: [TranslatePipe],
  templateUrl: './ref-test-details.html',
  host: {
    class: 'block',
  },
})
export class RefTestDetails {
  readonly refTest = input.required<RefTest>();
  private readonly translate = inject(TranslateService);
  protected readonly window = computed(() => {
    const { opensAtUtc, startBeforeUtc, timeZoneId } = this.refTest();
    const locale = this.translate.currentLang() || 'en';
    return {
      opening: formatScheduleTime(opensAtUtc, timeZoneId, locale),
      deadline: formatScheduleTime(startBeforeUtc, timeZoneId, locale),
    };
  });
}

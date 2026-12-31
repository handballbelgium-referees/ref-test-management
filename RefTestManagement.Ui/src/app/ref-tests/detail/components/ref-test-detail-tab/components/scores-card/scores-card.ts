import { Component, computed, inject, input } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { GetRefTestByIdQuery } from '../../../../../../../../graphql/generated';
import { formatScorePercentage, scoringResult, ScoringResult } from '../../../../../../shared/scoring-result';

type TestScore = Pick<Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>,
  'percentage' | 'questionScore' | 'questionTotal' | 'answerScore' | 'answerTotal' | 'scoringOutcome' | 'scoringPolicy'>;

@Component({
  selector: 'app-scores-card',
  imports: [TranslatePipe, ScoringResult],
  templateUrl: './scores-card.html',
  host: { class: 'block' },
})
export class ScoresCard {
  readonly refTest = input.required<TestScore>();
  readonly allowed = input.required<boolean>();
  private readonly language = inject(TranslateService).currentLang;
  protected readonly score = computed(() => scoringResult(this.refTest(), this.allowed()));
  protected readonly format = (value: number) => formatScorePercentage(value, this.language() || 'en');
  protected readonly policy = computed(() => {
    const state = this.score().state;
    return state === 'POLICY_UNKNOWN' || state === 'DENIED' || state === 'LOADING'
      ? null : this.refTest().scoringPolicy;
  });

  protected progress(points: number, total: number): number {
    return total > 0 ? Math.min(100, Math.max(0, points / total * 100)) : 0;
  }
}

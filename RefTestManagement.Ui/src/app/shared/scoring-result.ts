import { Component, computed, inject, input } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { ScoringOutcome } from '../../../graphql/generated';

export interface RecordedScore {
  percentage?: number | null;
  questionScore?: number | null;
  questionTotal?: number | null;
  answerScore?: number | null;
  answerTotal?: number | null;
  scoringOutcome?: ScoringOutcome | null;
  passingPercentage?: number | null;
  scoringPolicy?: { passingPercentage: number } | null;
}

type State = ScoringOutcome | 'DENIED' | 'LOADING';

const labels: Record<State, string> = {
  PASSED: 'scoring.passed',
  FAILED: 'scoring.failed',
  UNGRADED: 'scoring.ungraded',
  POLICY_UNKNOWN: 'scoring.unknown',
  DENIED: 'scoring.denied',
  LOADING: 'scoring.loadingResult',
};

/** Present a recorded decision. Rounded percentages can conceal a near miss. */
export function scoringResult(row: RecordedScore | null | undefined, allowed = true) {
  const value = row?.percentage;
  const hasGrade = typeof value === 'number' && Number.isFinite(value);
  let state: State;
  if (!allowed) state = 'DENIED';
  else if (!row) state = 'LOADING';
  else if (row.scoringOutcome === 'UNGRADED') state = 'UNGRADED';
  else if (!hasGrade) state = value === undefined ? 'LOADING' : 'UNGRADED';
  else state = row.scoringOutcome ?? 'POLICY_UNKNOWN';

  const passed = state === 'PASSED' ? true : state === 'FAILED' ? false : null;
  const threshold = row?.passingPercentage ?? row?.scoringPolicy?.passingPercentage;
  const percentage = hasGrade && (passed !== null || state === 'POLICY_UNKNOWN') ? value : null;
  return {
    state, key: labels[state], percentage, passed,
    threshold: passed !== null && typeof threshold === 'number' && Number.isInteger(threshold)
      && threshold >= 0 && threshold <= 100 ? threshold : null,
    progress: percentage == null ? 0 : Math.min(100, Math.max(0, percentage)),
  };
}

export function formatScorePercentage(value: number, language: string): string {
  return new Intl.NumberFormat(language || 'en', {
    style: 'percent', maximumFractionDigits: 2,
  }).format(value / 100);
}

/** List percentages use the recorded outcome for color and a localized screen-reader description. */
@Component({
  selector: 'app-scoring-result',
  imports: [TranslatePipe],
  host: {
    class: 'block min-w-0 wrap-anywhere',
    '[hidden]': "presentation() === 'mobile' && view().percentage === null && !ungraded()",
  },
  templateUrl: './scoring-result.html',
})
export class ScoringResult {
  readonly result = input.required<RecordedScore | null | undefined>();
  readonly allowed = input(true);
  readonly showScore = input(true);
  readonly showThreshold = input(false);
  readonly showUngraded = input(false);
  readonly presentation = input<'detail' | 'table' | 'mobile'>('detail');
  private readonly language = inject(TranslateService).currentLang;
  protected readonly view = computed(() => scoringResult(this.result(), this.allowed()));
  protected readonly ungraded = computed(() => this.showUngraded() && this.view().state === 'UNGRADED');

  protected format(value: number): string {
    return formatScorePercentage(value, this.language() || 'en');
  }
}

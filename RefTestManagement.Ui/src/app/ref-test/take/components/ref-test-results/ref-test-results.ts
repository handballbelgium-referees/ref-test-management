import { Component, computed, input } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { AnswersSummary } from '../../../../ref-tests/detail/components/ref-test-questions-tab/components/answers-summary/answers-summary';
import { QuestionCard as ReviewQuestionCard } from '../../../../ref-tests/detail/components/ref-test-questions-tab/components/question-card/question-card';
import { formatScorePercentage, ScoringResult, scoringResult } from '../../../../shared/scoring-result';
import { Question, RefTestResult } from '../../state/ref-test.models';

@Component({
  selector: 'app-ref-test-results',
  imports: [TranslatePipe, ReviewQuestionCard, AnswersSummary, ScoringResult],
  templateUrl: './ref-test-results.html',
  host: {
    class: 'block',
  },
})
export class RefTestResults {
  readonly questions = input.required<Question[]>();
  readonly result = input.required<RefTestResult>();
  readonly emailDelayMinutes = input.required<number>();
  readonly currentLanguage = input.required<string>();
  readonly selectedAnswerIds = input.required<string[]>();

  protected readonly selectedAnswerIdsSet = computed(() => new Set(this.selectedAnswerIds()));
  protected readonly score = computed(() => scoringResult(this.result()));
  protected readonly percentage = computed(() => {
    const value = this.score().percentage;
    return value === null ? null : formatScorePercentage(value, this.currentLanguage());
  });
  protected readonly reviewQuestions = computed(() =>
    this.questions().map((question) => ({
      id: question.id,
      number: question.number ?? '',
      phrase: question.phrase,
      answers: question.answers.map((answer) => ({
        id: answer.id,
        number: answer.number ?? '',
        phrase: answer.phrase,
        isCorrect: answer.isCorrect ?? false,
      })),
    })),
  );

  protected readonly answeredQuestionsCount = computed(
    () =>
      this.questions().filter((question) =>
        question.answers.some((answer) => this.selectedAnswerIdsSet().has(answer.id)),
      ).length,
  );
}

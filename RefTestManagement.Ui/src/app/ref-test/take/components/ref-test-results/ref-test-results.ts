import { Component, computed, input, output } from '@angular/core';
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
  readonly currentLanguage = input.required<string>();
  readonly selectedAnswerIds = input.required<string[]>();
  readonly refreshing = input(false);
  readonly refreshFailed = input(false);
  readonly refreshRequested = output<void>();

  protected readonly selectedAnswerIdsSet = computed(() => new Set(this.selectedAnswerIds()));
  protected readonly score = computed(() => scoringResult(this.result()));
  protected readonly percentage = computed(() => {
    const value = this.score().percentage;
    return value === null ? null : formatScorePercentage(value, this.currentLanguage());
  });
  protected readonly reviewQuestions = computed(() => {
    const result = this.result();
    if (result.scoreAvailability !== 'RELEASED' || result.reviewAvailability !== 'RELEASED') return [];

    // A missing key must never be shown as an incorrect answer.
    const questions = this.questions();
    if ((result.questionTotal != null && questions.length !== result.questionTotal) ||
        questions.some(q => !q.answers.length || q.answers.some(a => typeof a.isCorrect !== 'boolean'))) {
      return [];
    }

    return questions.map((question) => ({
      id: question.id,
      number: question.number ?? '',
      phrase: question.phrase,
      answers: question.answers.map((answer) => ({
        id: answer.id,
        number: answer.number ?? '',
        phrase: answer.phrase,
        isCorrect: answer.isCorrect === true,
      })),
    }));
  });

  protected readonly canRefresh = computed(() => {
    const { scoreAvailability, reviewAvailability } = this.result();
    return scoreAvailability === 'PENDING' || reviewAvailability === 'PENDING' ||
      (scoreAvailability === 'RELEASED' && reviewAvailability === 'RELEASED' && !this.reviewQuestions().length);
  });

  protected readonly answeredQuestionsCount = computed(
    () =>
      this.questions().filter((question) =>
        question.answers.some((answer) => this.selectedAnswerIdsSet().has(answer.id)),
      ).length,
  );
}

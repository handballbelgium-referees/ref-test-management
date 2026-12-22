import { Component, input, output } from '@angular/core';
import { TranslationPipe } from '../../../../pipes/translation-pipe';

@Component({
  selector: 'app-answer-option',
  templateUrl: './answer-option.html',
  imports: [TranslationPipe],
  host: {
    class: 'block',
  },
})
export class AnswerOption {
  readonly disabled = input(false);
  readonly phrase = input.required<Record<string, string>>();
  readonly selected = input.required<boolean>();
  readonly currentLanguage = input.required<string>();
  protected readonly answerClick = output<void>();
}

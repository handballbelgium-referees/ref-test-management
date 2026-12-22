import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { disabled, form, FormField, min, required } from '@angular/forms/signals';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  GetRefTestByIdQuery,
  UpdateRefTestConfigurationInput,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import { QuestionSearchAutocomplete } from '../../../../../../create/components/question-search-autocomplete/question-search-autocomplete';
import { TitleAutocomplete } from '../../../../../../create/components/title-autocomplete/title-autocomplete';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

interface IConfigurationData {
  id: string;
  title: { id?: string; name: string } | null;
  numberOfQuestions: number;
  maxTimeInMinutes: number;
}

@Component({
  selector: 'app-update-configuration-dialog',
  imports: [
    TranslatePipe,
    FormField,
    TitleAutocomplete,
    QuestionSearchAutocomplete,
    Banner,
    Dialog,
  ],
  templateUrl: './update-configuration-dialog.html',
})
export class UpdateConfigurationDialog {
  private readonly _translate = inject(TranslateService);

  protected readonly modes = ['keep', 'specific', 'random'] as const;
  protected readonly mode = signal<'keep' | 'specific' | 'random'>('keep');

  protected readonly configurationModel = signal<IConfigurationData>({
    id: '',
    title: null,
    numberOfQuestions: 30,
    maxTimeInMinutes: 60,
  });

  protected readonly configurationForm = form(this.configurationModel, (schema) => {
    required(schema.id);
    required(schema.title, {
      message: 'ref_tests.detail.edit_configuration.title_required',
    });
    required(schema.numberOfQuestions, {
      message: 'ref_tests.detail.edit_configuration.number_of_questions_required',
      when: () => this.selectedQuestions().length === 0,
    });
    disabled(schema.numberOfQuestions, () => this.mode() !== 'random');
    min(schema.numberOfQuestions, 1, {
      message: 'ref_tests.detail.edit_configuration.number_of_questions_min',
    });
    required(schema.maxTimeInMinutes, {
      message: 'ref_tests.detail.edit_configuration.max_time_required',
    });
    min(schema.maxTimeInMinutes, 1, {
      message: 'ref_tests.detail.edit_configuration.max_time_min',
    });
  });

  protected readonly selectedQuestions = signal<
    Array<{ number: string; phrase: Record<string, string> }>
  >([]);
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly initialData = input.required<RefTest | undefined>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<UpdateRefTestConfigurationInput>();
  protected readonly cancel = output<void>();

  protected readonly canSave = computed(() => {
    const count = this.mode() === 'specific' ? this.selectedQuestions().length :
      this.mode() === 'keep' ? this.initialData()?.numberOfQuestions : this.configurationModel().numberOfQuestions;
    return !!count && Number.isInteger(count) && count > 0 && count <= 200 &&
      this.configurationForm().valid() && !this.loading();
  });

  protected readonly specificQuestionNumbers = computed(() => {
    return this.selectedQuestions()
      .map((q) => q.number)
      .join(', ');
  });

  protected readonly titleValue = computed(() => {
    return this.configurationModel().title?.name || '';
  });

  protected readonly currentLanguage = this._translate.currentLang;

  constructor() {
    effect(() => {
      if (this.show()) {
        document.body.style.overflow = 'hidden';
      } else {
        document.body.style.overflow = '';
      }
    });

    effect(() => {
      const initial = this.initialData();
      if (!initial || !this.show()) return;
      this.mode.set('keep');
      const titleValue = initial.title ? { id: initial.title.id, name: initial.title.value } : null;
      this.configurationModel.set({
        id: initial.id,
        title: titleValue,
        numberOfQuestions: initial.numberOfQuestions,
        maxTimeInMinutes: initial.maxTimeInMinutes,
      });

      this.selectedQuestions.set(
        initial.questions
          ?.filter((q) => !!q)
          .map((q) => ({
            number: q.number,
            phrase: q.phrase as Record<string, string>,
          })) ?? [],
      );
    });
  }

  protected choose(mode: 'keep' | 'specific' | 'random'): void {
    this.mode.set(mode);
    this.configurationModel.update((data) => ({
      ...data,
      numberOfQuestions: mode === 'specific' ? this.selectedQuestions().length :
        (this.initialData()?.numberOfQuestions ?? 0),
    }));
  }

  protected onQuestionSelect(question: { number: string; phrase: Record<string, string> }): void {
    const current = this.selectedQuestions();
    if (!current.some((q) => q.number === question.number)) {
      this.selectedQuestions.set([...current, question]);
      this.updateQuestionCount();
    }
  }

  protected onQuestionRemove(questionNumber: string): void {
    this.selectedQuestions.update((current) => current.filter((q) => q.number !== questionNumber));
    this.updateQuestionCount();
  }

  private updateQuestionCount(): void {
    const count = this.selectedQuestions().length;
    const current = this.configurationModel();
    this.configurationModel.set({
      ...current,
      numberOfQuestions: count,
    });
  }

  protected onTitleSelect(title: { id?: string; name: string }): void {
    const current = this.configurationModel();
    this.configurationModel.set({
      ...current,
      title: title.name ? title : null,
    });
  }

  protected onConfirm(): void {
    if (!this.canSave()) {
      this.configurationForm().markAsTouched();
      return;
    }

    const data = this.configurationModel();

    const questionNumbers =
      this.mode() === 'specific' ? this.selectedQuestions().map((q) => q.number) : null;

    this.confirm.emit({
      id: data.id,
      title: {
        id: data.title?.id,
        name: data.title?.id ? undefined : data.title?.name,
      },
      numberOfQuestions: questionNumbers ? questionNumbers.length : data.numberOfQuestions,
      maxTimeInMinutes: data.maxTimeInMinutes,
      randomQuestions: this.mode() === 'random',
      specificQuestionNumbers: questionNumbers || undefined,
    });
  }
}

import { Component, computed, DOCUMENT, effect, inject, input, output, signal } from '@angular/core';
import { disabled, form, FormField, min, required } from '@angular/forms/signals';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  GetRefTestByIdQuery,
  UpdateRefTestConfigurationInput,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import { QuestionSearchAutocomplete } from '../../../../../../create/components/question-search-autocomplete/question-search-autocomplete';
import { TitleAutocomplete } from '../../../../../../create/components/title-autocomplete/title-autocomplete';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

interface IConfigurationData {
  id: string;
  title: { id?: string; name: string } | null;
  numberOfQuestions: number;
  randomQuestionsForEachUser: boolean;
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
  protected readonly features = inject(FeatureCapabilities);
  private readonly canLoadChoices = computed(() => this.features.has('ChooseQuestions') && this.features.has('StaffQuestionReview'));
  private readonly _translate = inject(TranslateService);

  protected readonly configurationModel = signal<IConfigurationData>({
    id: '',
    title: null,
    numberOfQuestions: 30,
    randomQuestionsForEachUser: false,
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
    disabled(schema.numberOfQuestions, () => this.selectedQuestions().length > 0 || !this.features.has('RedrawQuestions'));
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
  private readonly previousSelectedQuestions = signal<
    Array<{ number: string; phrase: Record<string, string> }>
  >([]);

  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly initialData = input.required<RefTest | undefined>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<UpdateRefTestConfigurationInput>();
  protected readonly cancel = output<void>();

  protected readonly canSave = computed(() => {
    return this.show() && this.initialData()?.id === this.configurationModel().id &&
      this.features.has('ChangeConfiguration') &&
      (!this.configurationModel().randomQuestionsForEachUser || this.features.has('RedrawQuestions')) &&
      (!this.selectedQuestions().length || this.features.has('ChooseQuestions')) &&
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
    const body = inject(DOCUMENT).body;
    effect(onCleanup => {
      if (this.show()) {
        const overflow = body.style.overflow;
        body.style.overflow = 'hidden';
        onCleanup(() => { body.style.overflow = overflow; });
      }
    });

    // Save and restore selected questions when randomQuestionsForEachUser is toggled
    effect(() => {
      const config = this.configurationModel();
      const currentSelected = this.selectedQuestions();

      if (config.randomQuestionsForEachUser) {
        // Checkbox is checked - save current questions and clear
        if (currentSelected.length > 0) {
          this.previousSelectedQuestions.set(currentSelected);
          this.selectedQuestions.set([]);
        }
      } else {
        // Checkbox is unchecked - restore previous questions
        const previous = this.previousSelectedQuestions();
        if (previous.length > 0 && currentSelected.length === 0) {
          this.selectedQuestions.set(previous);
          this.updateQuestionCount();
        }
      }
    });

    effect(() => {
      const initial = this.initialData();
      this.previousSelectedQuestions.set([]);
      if (!initial) {
        this.selectedQuestions.set([]);
        return;
      }
      const titleValue = initial.title ? { id: initial.title.id, name: initial.title.value } : null;
      this.configurationModel.set({
        id: initial.id,
        title: titleValue,
        numberOfQuestions: initial.numberOfQuestions,
        randomQuestionsForEachUser: false,
        maxTimeInMinutes: initial.maxTimeInMinutes,
      });

      this.selectedQuestions.set(this.canLoadChoices()
        ? initial.questions
          ?.filter((q) => !!q)
          .map((q) => ({
            number: q.number,
            phrase: q.phrase as Record<string, string>,
          })) ?? [] : [],
      );
    });
    effect(() => {
      if (this.show() && this.configurationModel().randomQuestionsForEachUser && !this.features.has('RedrawQuestions')) {
        this.cancel.emit();
      }
    });
  }

  protected onQuestionSelect(question: { number: string; phrase: Record<string, string> }): void {
    if (!this.features.has('ChooseQuestions') || !this.features.has('SearchQuestions')) return;
    const current = this.selectedQuestions();
    if (!current.some((q) => q.number === question.number)) {
      this.selectedQuestions.set([...current, question]);
      this.updateQuestionCount();
    }
  }

  protected onQuestionRemove(questionNumber: string): void {
    if (!this.features.has('ChooseQuestions')) return;
    this.selectedQuestions.update((current) => current.filter((q) => q.number !== questionNumber));
    this.updateQuestionCount();
  }

  private updateQuestionCount(): void {
    const count = this.selectedQuestions().length;
    const current = this.configurationModel();
    this.configurationModel.set({
      ...current,
      numberOfQuestions: count > 0 ? count : this.initialData()?.numberOfQuestions ?? 30,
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
    if (!this.canSave()) return;
    if (this.configurationForm().invalid()) {
      this.configurationForm().markAsTouched();
      return;
    }

    const data = this.configurationModel();

    const questionNumbers =
      this.selectedQuestions().length > 0 ? this.selectedQuestions().map((q) => q.number) : null;

    this.confirm.emit({
      id: data.id,
      title: {
        id: data.title?.id,
        name: data.title?.id ? undefined : data.title?.name,
      },
      numberOfQuestions: questionNumbers ? questionNumbers.length : data.numberOfQuestions,
      maxTimeInMinutes: data.maxTimeInMinutes,
      randomQuestions: data.randomQuestionsForEachUser,
      specificQuestionNumbers: questionNumbers || undefined,
    });
  }
}

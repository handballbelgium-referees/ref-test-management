import { configurationAvailable } from '../../../../../services/edit-eligibility';
import { editBaseline, reconcile, type EditSnapshot as RefTest } from '../../../../../services/edit-baseline';
import { map, Observable, timeout } from 'rxjs';
import { durationError } from '../../../../../../shared/ref-test-duration';
import { afterRenderEffect, Component, computed, ElementRef, inject, input, output, signal, viewChild } from '@angular/core';
import { disabled, form, FormField, min, required, validate } from '@angular/forms/signals';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  UpdateRefTestConfigurationInput,
  ResolveTitleMatchGQL,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import { QuestionSearchAutocomplete } from '../../../../../../create/components/question-search-autocomplete/question-search-autocomplete';
import { TitleAutocomplete } from '../../../../../../create/components/title-autocomplete/title-autocomplete';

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
    validate(schema.maxTimeInMinutes, ({ value }) => durationError(value()));
  });

  protected readonly selectedQuestions = signal<
    Array<{ number: string; phrase: Record<string, string> }>
  >([]);
  readonly refreshing = input(false);
  readonly failed = input(false);
  readonly uncertain = input(false);
  // Pending permission checks suspend the editor without destroying its draft.
  readonly checking = input(false);
  readonly allowed = input.required<boolean>();
  protected readonly retry = output<void>();
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly initialData = input.required<RefTest | undefined>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<UpdateRefTestConfigurationInput>();
  protected readonly cancel = output<void>();
  protected readonly edit = editBaseline(
    () => this.show() ? this.initialData() : undefined,
    (latest, previous) => this.merge(latest, previous),
  );

  private readonly notice = viewChild<ElementRef<HTMLElement>>('notice');
  protected readonly available = computed(() => {
    const record = this.initialData();
    return !!record && this.allowed() && configurationAvailable(record);
  });

  constructor() {
    afterRenderEffect(() => this.notice()?.nativeElement.focus());
  }

  protected readonly ready = computed(() => {
    const current = this.edit.baseline();
    return !!current?.editRevision && current === this.initialData() && !current.isAnonymized &&
      this.show() && this.available() && !this.edit.conflict() && !this.loading() &&
      !this.refreshing() && !this.failed();
  });

  private readonly titleMatch = inject(ResolveTitleMatchGQL);
  // Only a deliberate, verified new-name event can be adopted after a concurrent save.
  // Never infer that intent from the text of an initialized or reloaded form.
  private proposal?: { name: string };
  private readonly titleControl = viewChild(TitleAutocomplete);
  protected readonly titleResolved = computed(() => {
    const title = this.configurationModel().title;
    return !!title?.name.trim() && (this.titleControl()?.matches(title) ?? true);
  });

  protected readonly canSave = computed(() => {
    const count = this.mode() === 'specific' ? this.selectedQuestions().length :
      this.mode() === 'keep' ? this.initialData()?.numberOfQuestions : this.configurationModel().numberOfQuestions;
    return this.ready() && this.titleResolved() && !!count && Number.isInteger(count) && count > 0 && count <= 200 &&
      this.configurationForm().valid();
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

  private merge(latest: RefTest, previous?: RefTest, assigned = false): boolean | Observable<boolean> {
    const titleOf = (record: RefTest) => record.title ? { id: record.title.id, name: record.title.value } : null;
    const draft = this.configurationModel();
    const base = previous ?? latest;
    const title = reconcile(titleOf(base), previous && !assigned ? draft.title : titleOf(latest), titleOf(latest),
      (a, b) => a?.id === b?.id && a?.name === b?.name);
    const duration = reconcile(base.maxTimeInMinutes,
      previous ? draft.maxTimeInMinutes : latest.maxTimeInMinutes, latest.maxTimeInMinutes);

    // Keep the entire selection together. A random choice is a new intent even at the same count.
    const group = (record: RefTest) => JSON.stringify([record.numberOfQuestions,
      record.questions?.map(q => q?.number)]);
    const local = !previous || this.mode() === 'keep' ? group(base) :
      this.mode() === 'random' ? 'random' :
        JSON.stringify([this.selectedQuestions().length, this.selectedQuestions().map(q => q.number)]);
    if (previous && this.mode() !== 'keep' && previous.editRevision !== latest.editRevision &&
        (previous.questions?.length !== previous.numberOfQuestions ||
          latest.questions?.length !== latest.numberOfQuestions)) return false;
    const selection = reconcile(group(base), local, group(latest));
    if (duration.conflict || selection.conflict) return false;
    if (title.conflict) {
      const control = this.titleControl();
      const proposal = draft.title;
      const assigned = latest.title;
      if (!previous || !control || !proposal || proposal !== this.proposal || proposal.id ||
          !control.matches(proposal) || !assigned?.id || !latest.editRevision) return false;
      const revision = latest.editRevision;
      return this.titleMatch.fetch({
        variables: { value: proposal.name },
        fetchPolicy: 'no-cache',
        context: { queryDeduplication: false },
      }).pipe(timeout(10000), map(({ data, error }) => {
        const match = data?.refTestTitles;
        const row = match?.edges?.[0]?.node;
        return !error && match?.totalCount === 1 && match.pageInfo?.hasNextPage === false &&
          match.edges?.length === 1 && row?.id === assigned.id && row.value === assigned.value &&
          this.show() && this.available() && this.initialData() === latest && latest.editRevision === revision &&
          this.titleControl() === control && this.proposal === proposal && control.matches(proposal) &&
          this.configurationModel().title === proposal && this.merge(latest, previous, true) === true;
      }));
    }

    const keep = selection.value === group(latest) && (!previous || this.mode() === 'keep' ||
      group(base) !== group(latest));
    if (keep) {
      this.mode.set('keep');
      this.selectedQuestions.set(latest.questions?.filter(q => !!q).map(q => ({
        number: q.number, phrase: q.phrase as Record<string, string>,
      })) ?? []);
    }
    this.configurationModel.set({
      id: latest.id, title: title.value, maxTimeInMinutes: duration.value,
      numberOfQuestions: keep ? latest.numberOfQuestions : draft.numberOfQuestions,
    });
    return true;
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
    this.proposal = title.name && !title.id && this.titleControl()?.isVerifiedProposal(title) ? title : undefined;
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
      expectedRevision: this.edit.baseline()?.editRevision,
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

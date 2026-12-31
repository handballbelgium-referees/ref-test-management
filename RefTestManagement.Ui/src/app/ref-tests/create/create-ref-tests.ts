import {
  afterNextRender,
  Component,
  computed,
  DestroyRef,
  effect,
  ElementRef,
  inject,
  Injector,
  linkedSignal,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { applyEach, disabled, email, form, FormField, min, required } from '@angular/forms/signals';
import { ActivatedRoute, Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { catchError, first, map, of, tap } from 'rxjs';
import {
  CreateExamSessionInput,
  CreateRefTestsGQL,
  CreateRefTestsInput,
  CreateRefTestsMutation,
  GetPublicationDefaultsGQL,
  GetQuestionsByNumberGQL,
  GetScoreConfigurationGQL,
  RefTestScheduleInput,
} from '../../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../../auth/models/permissions';
import { PermissionsService } from '../../auth/services/permissions';
import { ExamSessionData } from '../../exam-sessions/exam-session-data';
import {
  duplicateMailboxes,
  ExamSessionReview,
  SessionReview,
  validParticipant,
  validSessionText,
} from '../../exam-sessions/exam-session-review';
import { Banner } from '../../services/banner';
import { ExamSchedule } from '../../shared/components/exam-schedule/exam-schedule';
import { RefTestCacheUpdater } from '../services/ref-test-cache-updater';
import { resolveSchedule, scheduleDraft, ScheduleDraft } from '../../shared/components/exam-schedule/schedule-time';
import { runMutation } from '../../shared/utils/apollo-utils';
import { PublicationSettings } from './components/publication-settings/publication-settings';
import { QuestionImportModal } from './components/question-import-modal/question-import-modal';
import { QuestionSearchAutocomplete } from './components/question-search-autocomplete/question-search-autocomplete';
import { RefTestUserListItem } from './components/ref-test-user-list-item/ref-test-user-list-item';
import { ScoringSettings } from './components/scoring-settings/scoring-settings';
import { TitleAutocomplete } from './components/title-autocomplete/title-autocomplete';
import { UserImportModal } from './components/user-import-modal/user-import-modal';
import { allowedPublication, newPublicationDraft, PublicationDraft, publicationInput } from './publication-draft';
import { newScoringDraft, ScoringDraft, scoringInput, validScoring, validScoringDefaults } from './scoring-draft';

interface StandaloneReview {
  input: CreateRefTestsInput;
  titleName: string;
  schedule: ScheduleDraft;
  scoring: ScoringDraft;
  publication: PublicationDraft;
}

const scoringRejections = ['REFTEST_SCORING_STALE', 'REFTEST_SCORING_FORBIDDEN', 'REFTEST_SCORING_INVALID'];
const publicationRejections = ['REFTEST_PUBLICATION_STALE', 'REFTEST_PUBLICATION_FORBIDDEN', 'REFTEST_PUBLICATION_INVALID'];

export interface IUserData {
  firstName: string;
  lastName: string;
  email: string;
}

interface IRefTestFormData {
  users: IUserData[];
  title: { id?: string; name: string } | null;
  numberOfQuestions: number;
  randomQuestionsForEachUser: boolean;
  maxTimeInMinutes: number;
  specificQuestionNumbers: string;
  sendResults: boolean;
}

function emptyForm(): IRefTestFormData {
  return {
    users: [{ firstName: '', lastName: '', email: '' }],
    title: null,
    numberOfQuestions: 30,
    randomQuestionsForEachUser: false,
    maxTimeInMinutes: 60,
    specificQuestionNumbers: '',
    sendResults: false,
  };
}

@Component({
  selector: 'app-create-ref-tests',
  imports: [
    TranslatePipe,
    FormField,
    RefTestUserListItem,
    UserImportModal,
    QuestionSearchAutocomplete,
    QuestionImportModal,
    TitleAutocomplete,
    ExamSchedule,
    ExamSessionReview,
    ScoringSettings,
    PublicationSettings,
  ],
  templateUrl: './create-ref-tests.html',
  host: {
    class: 'host',
  },
})
export class CreateRefTests {
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _createRefTestsGQL = inject(CreateRefTestsGQL);
  private readonly _getQuestionsByNumberGQL = inject(GetQuestionsByNumberGQL);
  private readonly _getScoreConfigurationGQL = inject(GetScoreConfigurationGQL);
  private readonly _getPublicationDefaultsGQL = inject(GetPublicationDefaultsGQL);
  private readonly _router = inject(Router);
  private readonly _translate = inject(TranslateService);
  private readonly _bannerService = inject(Banner);
  protected readonly sessionMode = inject(ActivatedRoute).snapshot.data['examSession'] === true;
  private readonly _sessions = this.sessionMode ? inject(ExamSessionData) : null;
  private readonly _standaloneCache = this.sessionMode ? null : inject(RefTestCacheUpdater);
  private readonly _permissions = inject(PermissionsService);
  private _draftRevision = 0;
  protected readonly offline = computed(() => this._sessions?.online() === false);
  protected readonly sessionName = signal('');
  protected readonly sessionNameField = form(this.sessionName);
  protected readonly titlePending = signal(false);
  protected readonly review = signal<SessionReview | null>(null);
  protected readonly standaloneReview = signal<StandaloneReview | null>(null);
  protected readonly scoringDraft = signal<ScoringDraft | null>(null);
  protected readonly loadingScoring = signal(false);
  protected readonly scoringError = signal('');
  protected readonly validRules = computed(() => validScoring(this.scoringDraft()));
  private readonly _scoringGrant = computed(() =>
    this._permissions.hasPermission(Permissions.RefTests.ConfigureScoring));
  protected readonly canOverride = linkedSignal(this._scoringGrant);
  protected readonly publicationDraft = signal<PublicationDraft | null>(null);
  protected readonly loadingPublication = signal(false);
  protected readonly publicationError = signal('');
  private readonly _publicationGrant = computed(() =>
    this._permissions.hasPermission(Permissions.RefTests.ConfigurePublication));
  protected readonly canConfigurePublication = linkedSignal(this._publicationGrant);
  protected readonly replayDenied = computed(() => {
    if (this.submissionError() !== 'examReview.uncertain') return '';
    const input = this.review()?.input;
    if (input?.publicationOverride && !this.canConfigurePublication()) return 'publicationCreation.replayDenied';
    if (input?.scoringOverride && !this.canOverride()) return 'scoring.replayDenied';
    return '';
  });
  protected readonly schedule = signal(scheduleDraft());
  protected readonly validSchedule = computed(() => !!resolveSchedule(this.schedule()));
  protected readonly submissionError = signal('');
  private readonly _denied = signal(false);
  protected readonly canCreate = computed(() =>
    !this._denied() && (this._sessions
      ? !!this._sessions.accessKey() && ExamSessionAccess.create.every(p => this._permissions.hasPermission(p))
      : this._permissions.hasPermission(Permissions.RefTests.Create)),
  );
  protected readonly requiresApproval = computed(() =>
    !this._permissions.hasPermission(Permissions.RefTests.Approve),
  );
  protected readonly canSearchTitles = computed(() =>
    !this.sessionMode || this._permissions.hasPermission(Permissions.RefTests.ViewTitles),
  );
  protected readonly canChooseQuestions = computed(() =>
    !this.sessionMode ||
    (this._permissions.hasPermission(Permissions.Questions.Search) &&
      this._permissions.hasPermission(Permissions.Questions.View)),
  );
  private readonly _reviewButton = viewChild<ElementRef<HTMLButtonElement>>('reviewButton');
  private readonly _standaloneHeading = viewChild<ElementRef<HTMLElement>>('standaloneHeading');
  private readonly _scoringAlert = viewChild<ElementRef<HTMLElement>>('scoringAlert');
  private readonly _publicationAlert = viewChild<ElementRef<HTMLElement>>('publicationAlert');
  private readonly _injector = inject(Injector);

  protected readonly messagesContainer = viewChild<ElementRef>('messagesContainer');

  // Angular v21 Signal Forms - model signal
  protected readonly refTestModel = signal(emptyForm());

  // Form field tree with validation schema
  protected readonly refTestForm = form(this.refTestModel, (schemaPath) => {
    // Validate each user in the array
    applyEach(schemaPath.users, (user) => {
      required(user.firstName, {
        message: 'ref_tests.create.form.users.first_name_required',
      });
      required(user.lastName, {
        message: 'ref_tests.create.form.users.last_name_required',
      });
      required(user.email, {
        message: 'ref_tests.create.form.users.email_required',
      });
      email(user.email, {
        message: 'ref_tests.create.form.users.email_invalid',
      });
    });

    // Validate title
    required(schemaPath.title, {
      message: 'ref_tests.create.form.title.required',
    });

    // Validate refTest configuration
    required(schemaPath.numberOfQuestions, {
      message: 'ref_tests.create.form.number_of_questions.required',
      when: () => {
        return this.selectedQuestions().length === 0;
      },
    });
    disabled(schemaPath.numberOfQuestions, () => {
      return this.selectedQuestions().length > 0;
    });
    disabled(schemaPath.randomQuestionsForEachUser, () => {
      return this.selectedQuestions().length > 0;
    });
    min(schemaPath.numberOfQuestions, 1, {
      message: 'ref_tests.create.form.number_of_questions.min',
    });

    required(schemaPath.maxTimeInMinutes, {
      message: 'ref_tests.create.form.max_time_in_minutes.required',
    });
    min(schemaPath.maxTimeInMinutes, 1, {
      message: 'ref_tests.create.form.max_time_in_minutes.min',
    });
  });

  // Additional state signals
  protected readonly loading = signal(false);
  protected readonly showImport = signal(false);
  protected readonly selectedQuestions = signal<
    Array<{ number: string; phrase: Record<string, string> }>
  >([]);
  protected readonly showQuestionImport = signal(false);
  protected readonly loadingQuestions = signal(false);
  protected readonly questionImportError = signal(false);
  private _questionImportText = '';
  readonly currentLanguage = this._translate.currentLang;

  // Computed signals
  protected readonly userCount = computed(() => this.refTestModel().users.length);

  constructor() {
    // Permission polls return new arrays even if the grants have not changed.
    let previous: string | undefined;
    effect(() => {
      const current = this._sessions?.creationAccessKey();
      const changed = previous !== undefined && current !== previous;
      previous = current;
      const allowed = this.canCreate();
      untracked(() => {
        if (!allowed || changed) this.clearDraft();
        if (allowed) {
          this.loadScoring();
          this.loadPublication();
        }
      });
    });
    effect(() => {
      if (!this.canOverride() && this.scoringDraft()?.override && !this.loading() &&
        this.submissionError() !== 'examReview.uncertain') {
        untracked(() => this.rejectScoring('REFTEST_SCORING_FORBIDDEN'));
      }
    });
    effect(() => {
      if (!this.canConfigurePublication() && this.publicationDraft()?.override && !this.loading() &&
        this.submissionError() !== 'examReview.uncertain') {
        untracked(() => this.rejectPublication('REFTEST_PUBLICATION_FORBIDDEN'));
      }
    });
  }

  protected loadPublication(): void {
    if (!this.canCreate() || this.loadingPublication()) return;
    const revision = this._draftRevision;
    this.publicationDraft.set(null);
    this.loadingPublication.set(true);
    this._getPublicationDefaultsGQL.fetch({
      variables: { inSession: this.sessionMode },
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }).pipe(
      first(),
      map(result => result.error ? null : result.data?.publicationDefaults),
      catchError(() => of(null)),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(defaults => {
      if (revision !== this._draftRevision || !this.canCreate()) return;
      this.loadingPublication.set(false);
      this.publicationDraft.set(newPublicationDraft(defaults, this.sessionMode));
    });
  }

  protected changePublication(draft: PublicationDraft): void {
    if (this.loading() || !this.canConfigurePublication() || this.submissionError() ||
      draft.inSession !== this.sessionMode || draft.defaults !== this.publicationDraft()?.defaults ||
      !allowedPublication(draft, draft.override ?? draft.defaults)) return;
    this.review.set(null);
    this.standaloneReview.set(null);
    this.publicationDraft.set(draft);
  }

  private rejectPublication(code: string): void {
    this.review.set(null);
    this.standaloneReview.set(null);
    this.submissionError.set('');
    if (code === 'REFTEST_PUBLICATION_FORBIDDEN') {
      this.publicationError.set('publicationCreation.forbidden');
      this.publicationDraft.update(draft => draft && { ...draft, override: null });
    } else {
      this.publicationError.set(code === 'REFTEST_PUBLICATION_STALE'
        ? 'publicationCreation.stale' : 'publicationCreation.invalid');
      this.loadPublication();
    }
    afterNextRender(() => this._publicationAlert()?.nativeElement.focus(), { injector: this._injector });
  }

  private revokePublicationOverride(): void {
    this.canConfigurePublication.set(false);
    this._permissions.refresh();
  }

  protected loadScoring(): void {
    if (!this.canCreate() || this.loadingScoring()) return;
    const revision = this._draftRevision;
    const override = this.scoringDraft()?.override;
    this.scoringDraft.set(null);
    this.loadingScoring.set(true);
    this._getScoreConfigurationGQL.fetch({
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }).pipe(
      first(),
      map(result => result.error ? null : result.data?.scoreConfiguration),
      catchError(() => of(null)),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(defaults => {
      if (revision !== this._draftRevision || !this.canCreate()) return;
      this.loadingScoring.set(false);
      if (validScoringDefaults(defaults)) {
        const draft = newScoringDraft(defaults);
        if (override && this.canOverride()) draft.override = override;
        this.scoringDraft.set(draft);
      }
    });
  }

  protected changeScoring(draft: ScoringDraft): void {
    if (this.loading() || !this.canOverride() || this.submissionError()) return;
    this.review.set(null);
    this.standaloneReview.set(null);
    this.scoringDraft.set(draft);
  }

  private rejectScoring(code: string): void {
    this.review.set(null);
    this.standaloneReview.set(null);
    this.submissionError.set('');
    if (code === 'REFTEST_SCORING_STALE') {
      this.scoringError.set('scoring.stale');
      this.loadScoring();
    } else if (code === 'REFTEST_SCORING_FORBIDDEN') {
      this.scoringError.set('scoring.forbidden');
      const draft = this.scoringDraft();
      if (draft) this.scoringDraft.set(newScoringDraft(draft.defaults));
    } else {
      this.scoringError.set('scoring.invalid');
    }
    afterNextRender(() => this._scoringAlert()?.nativeElement.focus(), { injector: this._injector });
  }

  private revokeOverride(): void {
    this.canOverride.set(false);
    this._permissions.refresh();
  }

  private clearDraft(): void {
    this._draftRevision++;
    this.review.set(null);
    this.standaloneReview.set(null);
    this.scoringDraft.set(null);
    this.scoringError.set('');
    this.loadingScoring.set(false);
    this.publicationDraft.set(null);
    this.publicationError.set('');
    this.loadingPublication.set(false);
    this.schedule.set(scheduleDraft());
    this.submissionError.set('');
    this.sessionName.set('');
    this.titlePending.set(false);
    this.showImport.set(false);
    this.onQuestionCancel();
    this.selectedQuestions.set([]);
    this.refTestModel.set(emptyForm());
    this.refTestForm().reset();
  }

  protected addUser(): void {
    const current = this.refTestModel();
    this.refTestModel.set({
      ...current,
      users: [...current.users, { firstName: '', lastName: '', email: '' }],
    });
  }

  protected removeUser(index: number): void {
    const current = this.refTestModel();
    const newUsers = current.users.filter((_, i) => i !== index);

    // Ensure at least one user remains
    if (newUsers.length === 0) {
      newUsers.push({ firstName: '', lastName: '', email: '' });
    }

    this.refTestModel.set({
      ...current,
      users: newUsers,
    });
  }

  protected toggleImport(): void {
    this.showImport.update((v) => !v);
  }

  protected toggleQuestionImport(): void {
    this.showQuestionImport.update((v) => !v);
  }

  protected onTitleInput(event: Event): void {
    if (!this.sessionMode || !(event.target instanceof HTMLInputElement)) return;
    const text = event.target.value;
    if (text === this.refTestModel().title?.name) return;

    // The autocomplete only emits after a selection or an exact lookup on blur.
    // Discard the previous ID immediately, without accepting an unverified new title.
    this.titlePending.set(!!text.trim());
    this.refTestModel.update((model) => ({ ...model, title: null }));
  }

  protected onTitleSelect(title: { id?: string; name: string }): void {
    this.titlePending.set(false);
    const current = this.refTestModel();
    this.refTestModel.set({
      ...current,
      title: title.name ? title : null,
    });
  }

  protected onQuestionSelect(question: { number: string; phrase: Record<string, string> }): void {
    const current = this.selectedQuestions();
    if (!current.some((q) => q.number === question.number)) {
      this.selectedQuestions.set([...current, question]);
      this.updateQuestionNumbersField();
      this.updateRandomQuestionsForEachUserField();
      this.resetQuestionCount();
    }
  }

  protected onQuestionRemove(questionNumber: string): void {
    this.selectedQuestions.update((current) => current.filter((q) => q.number !== questionNumber));
    this.updateQuestionNumbersField();
    this.resetQuestionCount();
  }

  private updateQuestionNumbersField(): void {
    const numbers = this.selectedQuestions()
      .map((q) => q.number)
      .join(', ');
    const current = this.refTestModel();
    this.refTestModel.set({
      ...current,
      specificQuestionNumbers: numbers,
    });
  }

  private updateRandomQuestionsForEachUserField(): void {
    const current = this.refTestModel();
    this.refTestModel.set({
      ...current,
      randomQuestionsForEachUser: false,
    });
  }

  private resetQuestionCount(): void {
    const count = this.selectedQuestions().length;
    const current = this.refTestModel();
    this.refTestModel.set({
      ...current,
      numberOfQuestions: count > 0 ? count : 30,
    });
  }

  protected onQuestionImport(text: string): void {
    if (this.loadingQuestions() || !this.canCreate() || !this.canChooseQuestions()) {
      return;
    }

    const lines = text
      .split('\n')
      .map((line) => line.trim())
      .filter((line) => line.length > 0);

    const questionNumbers = lines
      .flatMap((line) => line.split(','))
      .map((num) => num.trim())
      .filter((num) => num.length > 0);

    if (questionNumbers.length === 0) {
      this.showQuestionImport.set(false);
      this.questionImportError.set(false);
      this._questionImportText = '';
      return;
    }

    this.loadingQuestions.set(true);
    this.questionImportError.set(false);
    this._questionImportText = text;
    const revision = this._draftRevision;

    // Validate and add questions
    this._getQuestionsByNumberGQL
      .fetch({ variables: { numbers: questionNumbers } })
      .pipe(
        map((result) => {
          if (result.error) {
            throw result.error;
          }

          const questions = result.data?.questionsByNumber ?? [];
          return questions
            .filter((q) => q.phrase != null)
            .map((q) => ({
              number: q.number,
              phrase: q.phrase as Record<string, string>,
            }))
            .filter((q) => !this.selectedQuestions().some((sq) => sq.number === q.number));
        }),
        tap((validQuestions) => {
          if (validQuestions.length > 0 && revision === this._draftRevision &&
            this.canChooseQuestions() && this.canCreate()) {
            this.selectedQuestions.update((current) => [...current, ...validQuestions]);
            this.updateQuestionNumbersField();
          }
        }),
        tap(() => {
          this.loadingQuestions.set(false);
          this.showQuestionImport.set(false);
          this.questionImportError.set(false);
          this._questionImportText = '';
          this.resetQuestionCount();
        }),
        catchError(() => {
          this.loadingQuestions.set(false);
          this.questionImportError.set(true);
          return of([]);
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  protected onUserImport(text: string): void {
    const lines = text
      .split('\n')
      .map((line) => line.trim())
      .filter((line) => line.length > 0);

    const users: IUserData[] = [];

    lines.forEach((line) => {
      const parts = line.split(/\s+/);
      let firstName = '';
      let lastName = '';
      let email = '';

      if (parts.length >= 3) {
        email = parts[parts.length - 1];
        lastName = parts[parts.length - 2];
        firstName = parts.slice(0, parts.length - 2).join(' ');
      } else if (parts.length === 1 && parts[0].includes('@')) {
        email = parts[0];
        const [localPart] = email.split('@');
        firstName = localPart;
      }

      if (email) {
        users.push({ firstName, lastName, email });
      } else if (this.sessionMode) {
        // Keep malformed lines visible at their original position for review and correction.
        users.push({ firstName: line, lastName: '', email: '' });
      }
    });

    if (users.length > 0) {
      const current = this.refTestModel();
      // Filter out empty users (all fields empty)
      const nonEmptyUsers = current.users.filter(
        (user) => user.firstName.trim() || user.lastName.trim() || user.email.trim(),
      );
      this.refTestModel.set({
        ...current,
        users: [...nonEmptyUsers, ...users],
      });
    }

    this.showImport.set(false);
  }

  protected onUserCancel(): void {
    this.showImport.set(false);
  }

  protected onQuestionCancel(): void {
    this.showQuestionImport.set(false);
    this.questionImportError.set(false);
    this._questionImportText = '';
  }

  protected retryQuestionImport(): void {
    if (this._questionImportText) {
      this.onQuestionImport(this._questionImportText);
    }
  }

  protected onSubmit(): void {
    const scoring = this.scoringDraft();
    const publication = this.publicationDraft();
    if (this.loading() || this.loadingQuestions() || !this.canCreate() || this.review() || this.standaloneReview() ||
      this.submissionError() === 'scoring.uncertain' || !scoring || !this.validRules() || !publication) {
      return;
    }
    if (publication.override && !this.canConfigurePublication()) {
      this.rejectPublication('REFTEST_PUBLICATION_FORBIDDEN');
      return;
    }
    if (scoring.override && !this.canOverride()) {
      this.rejectScoring('REFTEST_SCORING_FORBIDDEN');
      return;
    }

    // Re-evaluate the clock at submission, even when the draft has not changed.
    const schedule = resolveSchedule(this.schedule());
    if (!schedule) {
      this._bannerService.error(this._translate.instant('examSchedule.invalid'));
      return;
    }

    if (this.sessionMode) {
      if (!this.titlePending()) {
        this.reviewSession(schedule, scoring, publication);
      }
      return;
    }

    // Check form validity
    if (this.refTestForm().invalid()) {
      // Mark all fields as touched to reveal validation errors
      this.refTestForm().markAsTouched();
      this._bannerService.error(this._translate.instant('ref_tests.create.form.validation_error'));
      return;
    }

    const formData = this.refTestModel();

    if (formData.users.length === 0) {
      this._bannerService.error(this._translate.instant('ref_tests.create.form.no_participants'));
      return;
    }

    const specificQuestions = formData.specificQuestionNumbers
      .split(',')
      .map((q) => q.trim())
      .filter((q) => q.length > 0);

    this.scoringError.set('');
    this.publicationError.set('');
    this.standaloneReview.set({
      scoring,
      publication,
      schedule: this.schedule(),
      titleName: formData.title?.name ?? '',
      input: {
        users: formData.users,
        title: formData.title?.id
          ? { id: formData.title.id }
          : { name: formData.title?.name ?? '' },
        numberOfQuestions: formData.numberOfQuestions,
        randomQuestionsForEachUser: formData.randomQuestionsForEachUser,
        maxTimeInMinutes: formData.maxTimeInMinutes,
        specificQuestionNumbers: specificQuestions.length > 0 ? specificQuestions : undefined,
        sendAutomatedInvitations: schedule.mode !== 'DISABLED',
        sendAutomatedResults: formData.sendResults,
        schedule,
        ...scoringInput(scoring),
        ...publicationInput(publication),
      },
    });
    afterNextRender(() => this._standaloneHeading()?.nativeElement.focus(), { injector: this._injector });
  }

  protected confirmStandalone(): void {
    const review = this.standaloneReview();
    if (!review || this.loading() || !this.canCreate()) return;
    if (review.input.publicationOverride && !this.canConfigurePublication()) {
      this.rejectPublication('REFTEST_PUBLICATION_FORBIDDEN');
      return;
    }
    if (review.scoring.override && !this.canOverride()) {
      this.rejectScoring('REFTEST_SCORING_FORBIDDEN');
      return;
    }
    if (!resolveSchedule(review.schedule)) {
      this.editSession();
      this._bannerService.error(this._translate.instant('examSchedule.invalid'));
      return;
    }
    const revision = this._draftRevision;
    runMutation(
      this._createRefTestsGQL.mutate({ variables: { input: review.input } }),
      this._destroyRef,
      {
        onStart: () => this.loading.set(true),
        onSuccess: (data: CreateRefTestsMutation['createRefTests']['createRefTestsResult']) => {
          if (revision !== this._draftRevision || !this.canCreate()) return;
          if (data) {
            this.standaloneReview.set(null);
            if (data.errors.length > 0) {
              // Show error banner with failed count
              this._bannerService.error(
                this._translate.instant('ref_tests.create.success.failed_info', {
                  count: data.failed,
                }),
              );
            }

            if (data.successfullyCreated > 0) {
              // Show success banner
              const successKey =
                data.successfullyCreated === 1
                  ? 'ref_tests.create.success.created_one'
                  : 'ref_tests.create.success.created_other';
              this._bannerService.success(
                this._translate.instant(successKey, { count: data.successfullyCreated }),
              );

              if (data.failed > 0) {
                // A partial success stays on this form, bypassing the list's fromCreate refresh.
                this._standaloneCache?.invalidateSchedules();
                // A shared mailbox cannot identify a row. The server returns one user per failed creation.
                const users = data.errors.map(({ user: { firstName, lastName, email } }) =>
                  ({ firstName, lastName, email }));
                this.refTestModel.update(model => ({ ...model, users }));
              } else {
                this.clearDraft();
              }
            }

            if (data.successfullyCreated > 0 && data.failed === 0) {
              this._router.navigate(['/ref-tests'], {
                state: { fromCreate: true },
              });
            }
          }
        },
        onError: (err) => {
          if (revision !== this._draftRevision || !this.canCreate()) return;
          const codes = CombinedGraphQLErrors.is(err)
            ? err.errors.map(e => String(e.extensions?.['code']))
            : [];
          if (codes.some(code => code.startsWith('AUTH_'))) {
            this._denied.set(true);
            this._permissions.refresh();
            return;
          }
          const publication = codes.find(code => publicationRejections.includes(code));
          if (publication) {
            if (publication === 'REFTEST_PUBLICATION_FORBIDDEN') this.revokePublicationOverride();
            this.rejectPublication(publication);
            return;
          }
          const rejection = codes.find(code => scoringRejections.includes(code));
          if (rejection) {
            if (rejection === 'REFTEST_SCORING_FORBIDDEN') this.revokeOverride();
            this.rejectScoring(rejection);
            return;
          }
          if (codes.includes('REFTEST_SCHEDULE_INVALID')) {
            this.standaloneReview.set(null);
            this._bannerService.error(this._translate.instant('examSchedule.invalid'));
          }
        },
        onComplete: () => {
          this.loading.set(false);
          // A standalone batch has no request ID. Never offer to repeat an unconfirmed write.
          if (this.standaloneReview() === review && this.canCreate() && !this._destroyRef.destroyed) {
            this.clearDraft();
            this.submissionError.set('scoring.uncertain');
            this._standaloneCache?.invalidateSchedules();
          }
        },
      },
      (result) => result.data?.createRefTests?.createRefTestsResult ?? null,
    );
  }

  protected checkTests(): void {
    this._router.navigate(['/ref-tests'], { state: { fromCreate: true } });
  }

  private reviewSession(schedule: RefTestScheduleInput, scoring: ScoringDraft, publication: PublicationDraft): void {
    const model = this.refTestModel();
    const titleName = model.title?.name.trim() ?? '';
    const numbers = model.specificQuestionNumbers.split(',').map((n) => n.trim()).filter(Boolean);
    const validSettings =
      validSessionText(this.sessionName()) && validSessionText(titleName) &&
      Number.isInteger(model.numberOfQuestions) && model.numberOfQuestions > 0 &&
      model.numberOfQuestions <= 200 &&
      Number.isInteger(model.maxTimeInMinutes) && model.maxTimeInMinutes > 0 &&
      model.maxTimeInMinutes <= 2147483647 &&
      (!numbers.length || (numbers.length === model.numberOfQuestions &&
        new Set(numbers).size === numbers.length && numbers.every(validSessionText)));
    const invalidRows = model.users.map((user, i) =>
      !validParticipant(user) || this.refTestForm.users[i]().invalid(),
    );
    const input: CreateExamSessionInput = {
      requestId: crypto.randomUUID(),
      name: this.sessionName().trim(),
      title: model.title?.id ? { id: model.title.id } : { name: titleName },
      numberOfQuestions: model.numberOfQuestions,
      maxTimeInMinutes: model.maxTimeInMinutes,
      selection: numbers.length ? 'FIXED'
        : model.randomQuestionsForEachUser ? 'RANDOM_PER_PARTICIPANT' : 'SHARED_RANDOM',
      specificQuestionNumbers: numbers.length ? numbers : undefined,
      sendAutomatedInvitations: schedule.mode !== 'DISABLED',
      sendAutomatedResults: model.sendResults,
      schedule,
      ...scoringInput(scoring),
      ...publicationInput(publication),
      rows: model.users.map((user) => ({
        rowKey: crypto.randomUUID(),
        firstName: user.firstName.trim(),
        lastName: user.lastName.trim(),
        email: user.email.trim(),
      })),
    };
    this.scoringError.set('');
    this.publicationError.set('');
    this.review.set({
      input,
      scoring,
      publication,
      schedule: this.schedule(),
      titleName,
      validSettings,
      invalidRows,
      duplicates: duplicateMailboxes(input.rows),
      canConfirm: validSettings && !invalidRows.includes(true) &&
        input.rows.length > 0 && input.rows.length <= 200,
    });
  }

  protected editSession(): void {
    if (this.loading() || this.submissionError() === 'examReview.uncertain' ||
      this.submissionError() === 'scoring.uncertain') return;
    this.review.set(null);
    this.standaloneReview.set(null);
    this.submissionError.set('');
    afterNextRender(() => this._reviewButton()?.nativeElement.focus(), { injector: this._injector });
  }

  protected async confirmSession(): Promise<void> {
    const review = this.review();
    if (!this._sessions || !this.canCreate() || !review?.canConfirm || this.loading() ||
      this.offline() || this.submissionError() === 'examSchedule.invalid') {
      return;
    }
    const replay = this.submissionError() === 'examReview.uncertain';
    if (review.input.publicationOverride && !this.canConfigurePublication()) {
      if (!replay) this.rejectPublication('REFTEST_PUBLICATION_FORBIDDEN');
      return;
    }
    if (review.input.scoringOverride && !this.canOverride()) {
      if (!replay) this.rejectScoring('REFTEST_SCORING_FORBIDDEN');
      return;
    }
    // A resubmission must be allowed to recover an existing receipt after the opening has passed.
    if (!replay && !resolveSchedule(review.schedule)) {
      this.submissionError.set('examSchedule.invalid');
      return;
    }

    this.loading.set(true);
    try {
      // Reuse the exact reviewed snapshot on an uncertain outcome. A new review issues fresh keys.
      const receipt = await this._sessions.create(review.input);
      if (this._destroyRef.destroyed || this.review() !== review || !this.canCreate()) return;
      const opened = await this._router.navigate(['/exam-sessions', receipt.sessionId]);
      if (!opened && this.review() === review) this.submissionError.set('examReview.uncertain');
    } catch (error) {
      if (this._destroyRef.destroyed || this.review() !== review) return;
      const code = error instanceof Error ? error.message : '';
      if (code === 'EXAM_SESSION_DENIED') {
        this._denied.set(true);
        this.clearDraft();
      } else if (publicationRejections.includes(code)) {
        if (code === 'REFTEST_PUBLICATION_FORBIDDEN') {
          this.revokePublicationOverride();
          if (replay) return;
        }
        this.rejectPublication(code);
      } else if (scoringRejections.includes(code)) {
        if (code === 'REFTEST_SCORING_FORBIDDEN') {
          this.revokeOverride();
          // Permission is checked before receipt lookup. Preserve the only safe retry.
          if (replay) return;
        }
        this.rejectScoring(code);
      } else if (code === 'REFTEST_SCHEDULE_INVALID' || code === 'EXAM_SESSION_WINDOW_CLOSED') {
        this.submissionError.set('examSchedule.invalid');
      } else {
        this.submissionError.set(code === 'EXAM_SESSION_INVALID' || code === 'EXAM_SESSION_STALE'
          ? 'examReview.revise'
          : 'examReview.uncertain');
      }
    } finally {
      this.loading.set(false);
    }
  }

  protected cancel(): void {
    if (this.loading()) return;
    if (this.sessionMode) this.clearDraft();
    this._router.navigate(['/']);
  }
}

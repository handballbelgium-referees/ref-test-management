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
import { catchError, first, map, of, Subject, takeUntil, tap } from 'rxjs';
import {
  CreateExamSessionInput,
  CreateRefTestsFromGroupsGQL,
  CreateRefTestsFromGroupsMutation,
  CreateRefTestsGQL,
  CreateRefTestsInput,
  CreateRefTestsMutation,
  GetExamCreationDefaultsGQL,
  GetExamCreationDefaultsQuery,
  GetQuestionsByNumberGQL,
  RefTestScheduleInput,
} from '../../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../../auth/models/permissions';
import { Auth } from '../../auth/services/auth';
import { PermissionsService } from '../../auth/services/permissions';
import { ExamSessionData, rosterRefusal, RosterRefusal } from '../../exam-sessions/exam-session-data';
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
import { resolveSchedule, scheduleDraft, ScheduleDraft, seedValidity } from '../../shared/components/exam-schedule/schedule-time';
import { runMutation } from '../../shared/utils/apollo-utils';
import { PublicationSettings } from './components/publication-settings/publication-settings';
import { QuestionImportModal } from './components/question-import-modal/question-import-modal';
import { QuestionSearchAutocomplete } from './components/question-search-autocomplete/question-search-autocomplete';
import { RefTestUserListItem } from './components/ref-test-user-list-item/ref-test-user-list-item';
import { ScoringSettings } from './components/scoring-settings/scoring-settings';
import { TitleAutocomplete } from './components/title-autocomplete/title-autocomplete';
import { UserImportModal } from './components/user-import-modal/user-import-modal';
import {
  ConfigurationAccess, extractExamConfiguration, projectExamConfiguration, resolveConfigurationChoices,
} from './exam-configuration-draft';
import { GroupPicker } from './groups/group-picker';
import { GroupRosterDraft, groupRosterInput, GroupRosterSelection } from './groups/group-roster-adapter';
import { RosterCandidate, rosterRows, serverReview } from './roster/roster-draft';
import { draftFeatures, type TemplatePreview } from './templates/template-data';
import { TemplateLibrary } from './templates/template-library';
import { allowedPublication, newPublicationDraft, PublicationDraft, publicationInput } from './publication-draft';
import { newScoringDraft, ScoringDraft, scoringInput, validScoring, validScoringDefaults } from './scoring-draft';

interface StandaloneReview {
  input: CreateRefTestsInput;
  titleName: string;
  schedule: ScheduleDraft;
  scoring: ScoringDraft;
  publication: PublicationDraft;
}

type BatchMutation = CreateRefTestsMutation | CreateRefTestsFromGroupsMutation;
type BatchResult = BatchMutation['createRefTests']['createRefTestsResult'];
type GroupState = Omit<GroupRosterDraft, 'rows' | 'capacity'> & {
  readonly rows: readonly Pick<RosterCandidate, 'key' | 'position'>[];
};

function contact({ firstName, lastName, email }: IUserData): IUserData {
  return { firstName, lastName, email };
}

type CreationDefaults = GetExamCreationDefaultsQuery['examCreationDefaults'];

function changedDefaults(before: CreationDefaults, after: CreationDefaults) {
  const changes: { key: string; previous: string; next: string; translated: boolean }[] = [];
  function compare(key: string, previous: string | number, next: string | number, translated = false) {
    if (previous !== next) changes.push({ key, previous: String(previous), next: String(next), translated });
  }
  const old = before.scoring;
  const current = after.scoring;
  const answer = (value: boolean) => value ? 'scoring.yes' : 'scoring.no';
  compare('creationDefaults.validity', before.validitySeconds, after.validitySeconds);
  compare('scoring.threshold', old.passingPercentage, current.passingPercentage);
  compare('scoring.wrong', old.inCorrect, current.inCorrect);
  compare('scoring.missed', old.notAnswered, current.notAnswered);
  compare('scoring.negative', answer(old.negativeScore), answer(current.negativeScore), true);
  compare('scoring.selectAll', answer(old.penalizeGuessingStrategy), answer(current.penalizeGuessingStrategy), true);
  for (const field of ['score', 'review'] as const) {
    compare('publicationPanel.' + field, 'publicationPanel.mode.' + before.publication[field],
      'publicationPanel.mode.' + after.publication[field], true);
  }
  return changes;
}

const scoringRejections = ['REFTEST_SCORING_STALE', 'REFTEST_SCORING_FORBIDDEN', 'REFTEST_SCORING_INVALID'];
const publicationRejections = ['REFTEST_PUBLICATION_STALE', 'REFTEST_PUBLICATION_FORBIDDEN', 'REFTEST_PUBLICATION_INVALID'];
// These codes are issued only before creation writes. Never display a provider message or question number.
const questionRejections = new Map([
  ['REFTEST_QUESTIONS_INVALID', 'fixedQuestions.invalid'],
  ['REFTEST_QUESTIONS_MISSING', 'fixedQuestions.missing'],
  ['REFTEST_QUESTIONS_UNAVAILABLE', 'fixedQuestions.unavailable'],
]);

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
    TemplateLibrary,
    GroupPicker,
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
  private readonly _getDefaults = inject(GetExamCreationDefaultsGQL);
  private readonly defaults = signal<CreationDefaults | null>(null);
  private retainedScoring: ScoringDraft['override'] = null;
  private retainedPublication: PublicationDraft['override'] = null;
  private readonly defaultsAlert = viewChild<ElementRef<HTMLElement>>('defaultsAlert');
  protected readonly defaultsNotice = signal('');
  protected readonly differences = signal<ReturnType<typeof changedDefaults>>([]);
  private readonly _router = inject(Router);
  private readonly _translate = inject(TranslateService);
  private readonly _bannerService = inject(Banner);
  protected readonly sessionMode = inject(ActivatedRoute).snapshot.data['examSession'] === true;
  private readonly _sessions = this.sessionMode ? inject(ExamSessionData) : null;
  private readonly _standaloneAuth = this.sessionMode ? null : inject(Auth);
  private readonly staff = this._sessions?.staff ?? this._standaloneAuth?.session;
  private readonly cancelDefaults = new Subject<void>();
  private resumeDefaults = false;
  private readonly standaloneSubject = computed(() =>
    this._standaloneAuth?.authenticationState().status === 'authenticated'
      ? this._standaloneAuth.user()?.sub : undefined,
  );
  private readonly _standaloneCache = this.sessionMode ? null : inject(RefTestCacheUpdater);
  private readonly _permissions = inject(PermissionsService);
  protected readonly features = draftFeatures(
    () => this._sessions ? this._sessions.creationAccessKey() : this.standaloneSubject(), this.staff,
  );
  private readonly cancelLookup = new Subject<void>();
  protected readonly pendingTitle = signal('');
  private _draftRevision = 0;
  protected readonly offline = computed(() => this._sessions?.online() === false);
  protected readonly sessionName = signal('');
  protected readonly sessionNameField = form(this.sessionName);
  protected readonly titlePending = signal(false);
  protected readonly review = signal<SessionReview | null>(null);
  protected readonly standaloneReview = signal<StandaloneReview | null>(null);
  protected readonly scoringDraft = signal<ScoringDraft | null>(null);
  protected readonly loadingDefaults = signal(false);
  protected readonly scoringError = signal('');
  protected readonly validRules = computed(() => validScoring(this.scoringDraft()));
  private readonly _scoringGrant = computed(() =>
    this._permissions.hasPermission(Permissions.RefTests.ConfigureScoring));
  protected readonly canOverride = linkedSignal(this._scoringGrant);
  protected readonly publicationDraft = signal<PublicationDraft | null>(null);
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
  protected readonly schedule = signal(scheduleDraft(undefined, 0));
  protected readonly validSchedule = computed(() => !!resolveSchedule(this.schedule()));
  protected readonly submissionError = signal('');
  protected readonly reconcileFirst = computed(() => this.submissionError() === 'groupCreation.checkSessions' ||
    this.submissionError() === 'scoring.uncertain');
  private readonly uncertainWrite = computed(() => this.reconcileFirst() || this.submissionError() === 'examReview.uncertain');
  private readonly _denied = signal(false);
  protected readonly canCreate = computed(() =>
    !this._denied() && (this._sessions
      ? !!this._sessions.accessKey() && ExamSessionAccess.create.every(p => this._permissions.hasPermission(p))
      : !!this.standaloneSubject() && this._permissions.hasPermission(Permissions.RefTests.Create)),
  );
  protected readonly requiresApproval = computed(() =>
    !this._permissions.hasPermission(Permissions.RefTests.Approve),
  );
  // Keep the permission/identity boundary separate. Losing access clears private drafts,
  // while disabling a feature only blocks new work until the organizer resolves the choice.
  protected readonly featureReady = computed(() =>
    this.features.has(this.sessionMode ? 'CreateSessions' : 'CreateStandalone') &&
    (!this.requiresApproval() || this.features.has('SubmitForApproval')),
  );
  protected readonly canAddUsers = computed(() =>
    this.featureReady() && (this.sessionMode || this.features.has('CreateBatch')),
  );
  protected readonly canPasteUsers = computed(() => this.canAddUsers() && this.features.has('PasteParticipants'));
  protected readonly canSearchTitles = computed(() =>
    this.featureReady() && this.features.has('SuggestTitles') &&
    this._permissions.hasPermission(Permissions.RefTests.ViewTitles),
  );
  protected readonly canChooseQuestions = computed(() =>
    this.featureReady() && this.features.has('ChooseQuestions'),
  );
  protected readonly canSearchQuestions = computed(() =>
    this.canChooseQuestions() && this.features.has('SearchQuestions') &&
    this._permissions.hasPermission(Permissions.Questions.Search),
  );
  protected readonly canPasteQuestions = computed(() =>
    this.canChooseQuestions() && this.features.has('LookupQuestions') && this.features.has('PasteQuestions') &&
    this._permissions.hasPermission(Permissions.Questions.View),
  );
  protected readonly customScoring = computed(() =>
    this.canOverride() && this.features.has('CustomScoring'),
  );
  protected readonly customPublication = computed(() =>
    this.canConfigurePublication() && this.features.has('CustomPublication'),
  );
  protected readonly incompatibleSchedule = computed(() => {
    const draft = this.schedule();
    if (draft.mode !== 'DISABLED' && !this.features.has('NewAutoInvitations')) return true;
    if (this.features.has('CustomWindows')) return false;
    return !draft.immediate || draft.fixed ||
      draft.mode !== 'DISABLED' && draft.mode !== 'AS_SOON_AS_ELIGIBLE' ||
      draft.days * 86400 + draft.hours * 3600 + draft.minutes * 60 + draft.seconds !== this.defaults()?.validitySeconds;
  });
  protected readonly incompatible = computed(() => {
    const model = this.refTestModel();
    return this.rulesNeedReview() || (this.fixedDraft() && !this.configurationAccess().fixed) ||
      (!!model.specificQuestionNumbers && !this.canChooseQuestions()) ||
      (model.randomQuestionsForEachUser && !this.features.has('IndividualDraw')) ||
      (model.sendResults && !this.features.has('NewAutoResults')) ||
      (!!this.scoringDraft()?.override && !this.features.has('CustomScoring')) ||
      (!!this.publicationDraft()?.override && !this.features.has('CustomPublication')) || this.incompatibleSchedule();
  });
  protected readonly blocked = computed(() =>
    !!this.picker() || this.groupReviewNeeded() || !this.featureReady() || this.incompatible() ||
    this.unresolvedQuestions() || (this.userCount() > 1 && !this.canAddUsers()),
  );
  private readonly _reviewButton = viewChild<ElementRef<HTMLButtonElement>>('reviewButton');
  private readonly _standaloneHeading = viewChild<ElementRef<HTMLElement>>('standaloneHeading');
  private readonly _scoringAlert = viewChild<ElementRef<HTMLElement>>('scoringAlert');
  private readonly _publicationAlert = viewChild<ElementRef<HTMLElement>>('publicationAlert');
  private readonly _injector = inject(Injector);

  protected readonly messagesContainer = viewChild<ElementRef>('messagesContainer');

  // Angular v21 Signal Forms - model signal
  protected readonly refTestModel = signal(emptyForm());

  private readonly templatesButton = viewChild<ElementRef<HTMLButtonElement>>('templatesButton');
  protected readonly templatesOpen = signal(false);
  protected readonly canBrowseTemplates = computed(() => this.canCreate() && this.featureReady() &&
    this.features.has('Templates') && this._permissions.hasPermission(Permissions.Templates.View));
  protected readonly canOpenTemplates = computed(() => this.canBrowseTemplates() && !this.loading() &&
    !this.picker() && !this.review() && !this.standaloneReview() && !this.uncertainWrite());
  protected readonly templateMarker = computed(() => this.defaults()?.marker ?? '');
  protected readonly configurationAccess = computed<ConfigurationAccess>(() => ({
    fixed: this.canChooseQuestions() && this.features.has('LookupQuestions') &&
      this._permissions.hasPermission(Permissions.Questions.View),
    individual: this.features.has('IndividualDraw'),
    customWindows: this.features.has('CustomWindows'),
    invitations: this.features.has('NewAutoInvitations'),
    results: this.features.has('NewAutoResults'),
    scoring: this.customScoring(),
    publication: this.customPublication(),
  }));
  protected readonly templateConfiguration = computed(() => {
    if (!this.canOpenTemplates() || this.loadingDefaults() || this.loadingQuestions() ||
      this.unresolvedQuestions() || this.rulesNeedReview()) return null;
    const model = this.refTestModel();
    const numbers = this.selectedQuestions().map(question => question.number);
    if (model.specificQuestionNumbers !== numbers.join(', ') || (numbers.length && model.randomQuestionsForEachUser))
      return null;
    return extractExamConfiguration({
      marker: this.templateMarker(),
      selection: numbers.length ? 'FIXED' : model.randomQuestionsForEachUser ? 'RANDOM_PER_PARTICIPANT' : 'SHARED_RANDOM',
      numberOfQuestions: model.numberOfQuestions, maxTimeInMinutes: model.maxTimeInMinutes,
      specificQuestionNumbers: numbers, schedule: this.schedule(), sendAutomatedResults: model.sendResults,
      scoring: this.scoringDraft(), publication: this.publicationDraft(), problems: [],
    }, this.configurationAccess());
  });

  protected readonly formGeneration = signal({ id: 0 });
  protected readonly filledParticipants = computed(() => this.refTestModel().users.filter(row =>
    row.email || row.firstName || row.lastName).length);
  protected readonly fixedDraft = signal(false);
  protected readonly missingNumbers = signal<string[]>([]);
  protected readonly checkingNumbers = signal(false);
  protected readonly lookupError = signal('');
  protected readonly unresolvedQuestions = computed(() => this.fixedDraft() &&
    (!this.selectedQuestions().length || this.missingNumbers().length > 0 || this.checkingNumbers() ||
      !!this.editingNumber() || !!this.lookupError()));
  protected readonly rulesNeedReview = signal(false);
  private requireExplicitCorrections = false;
  protected readonly editingNumber = signal('');
  private readonly cancelCheck = new Subject<void>();
  private readonly inputRevision = signal(0);
  private revision = 0;
  // The dialog also needs to detect programmatic edits and async completions between renders.
  protected readonly draftRevision = computed(() => {
    this.inputRevision();
    this.formGeneration();
    this.refTestModel();
    this.sessionName();
    this.pendingTitle();
    this.titlePending();
    this.selectedQuestions();
    this.missingNumbers();
    this.editingNumber();
    this.lookupError();
    this.showImport();
    this.showQuestionImport();
    this.loadingQuestions();
    this.checkingNumbers();
    this.questionImportError();
    this.schedule();
    this.scoringDraft();
    this.publicationDraft();
    this.defaults();
    this.loadingDefaults();
    this.configurationAccess();
    this.groupState();
    this.canAddUsers();
    this.requiresApproval();
    this._sessions ? this._sessions.creationAccessKey() : this.standaloneSubject();
    return ++this.revision;
  });

  protected bufferChanged(): void {
    // Include pending input in child controls without retaining a second copy of its contents.
    this.inputRevision.update(value => value + 1);
  }

  protected applyTemplate({ source, revision, resets }: { source: TemplatePreview; revision: number; resets: string[] }): void {
    if (this.features.checking() || !this.templatesOpen() || !this.canOpenTemplates() ||
        this.offline() || revision !== this.draftRevision()) return;
    const defaults = source.defaults;
    const draft = projectExamConfiguration(source, defaults, this.sessionMode, this.configurationAccess());
    const next = draft && resolveConfigurationChoices(draft, resets, defaults, this.sessionMode);
    if (!next?.selection || !next.scoring || !next.publication || !next.schedule || next.sendAutomatedResults === null) return;
    const numbers = next.specificQuestionNumbers;
    const missing = next.problems.map(problem => numbers[problem.position!]);
    const model = {
      ...emptyForm(), numberOfQuestions: next.numberOfQuestions, maxTimeInMinutes: next.maxTimeInMinutes,
      randomQuestionsForEachUser: next.selection === 'RANDOM_PER_PARTICIPANT',
      specificQuestionNumbers: numbers.join(', '), sendResults: next.sendAutomatedResults,
    };

    // No source identifier or version follows the reviewed configuration into the exam.
    this.clearDraft();
    this.requireExplicitCorrections = true;
    this.defaults.set(defaults);
    this.schedule.set(next.schedule);
    this.scoringDraft.set(next.scoring);
    this.publicationDraft.set(next.publication);
    this.fixedDraft.set(next.selection === 'FIXED');
    this.missingNumbers.set(missing);
    this.selectedQuestions.set(numbers.map(number => ({ number, phrase: {} })));
    this.refTestModel.set(model);
    this.closeTemplates();
  }

  protected openTemplates(): void {
    if (!this.features.checking() && this.canOpenTemplates()) this.templatesOpen.set(true);
  }

  protected closeTemplates(): void {
    this.templatesOpen.set(false);
    this.focusAfterRender(() => this.templatesButton()?.nativeElement.focus());
  }

  private focusAfterRender(focus: () => void): void {
    const lifetime = this.staff?.lifetime;
    const revision = this._draftRevision;
    afterNextRender(() => {
      if (!lifetime?.aborted && revision === this._draftRevision && !this.features.checking() && this.canCreate()) focus();
    }, { injector: this._injector });
  }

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

  // Keep the source mapping outside signal forms. The ordinary creation inputs can
  // never accidentally serialize directory metadata or local conflict decisions.
  protected readonly groupState = signal<GroupState | null>(null);
  protected readonly picker = signal<{ draft: GroupRosterDraft; revision: number; reviewOnly: boolean } | null>(null);
  private readonly groupsButton = viewChild<ElementRef<HTMLButtonElement>>('groupsButton');
  private readonly reviewGroupsButton = viewChild<ElementRef<HTMLButtonElement>>('reviewGroupsButton');
  private readonly groupGrant = computed(() => this._permissions.hasPermission(Permissions.ParticipantGroups.View));
  protected readonly canImportGroups = computed(() => this.canCreate() && this.featureReady() &&
    this.groupGrant() && this.features.has('ImportParticipantGroups'));
  protected readonly canOpenGroups = computed(() => this.canImportGroups() && !this.templatesOpen() &&
    !this.review() && !this.standaloneReview() && !this.loading() && !this.offline() &&
    !this.showImport() && !this.showQuestionImport() && !this.submissionError());
  protected readonly pickerValid = computed(() => this.canOpenGroups() &&
    this.picker()?.draft.capacity === (this.canAddUsers() ? 200 : 1) && this.picker()?.revision === this.draftRevision());
  protected readonly groupReviewNeeded = computed(() => !!this.groupState() &&
    (!this.canImportGroups() || !groupRosterInput(this.rosterDraft(), this.sessionMode)));
  private readonly stopBatch = new Subject<void>();
  private rosterRevision = 0;

  private rosterDraft(preview = false): GroupRosterDraft {
    const state = this.groupState();
    const rows = this.refTestModel().users.map((user, i) => {
      const ref = state?.rows[i];
      const binding = ref && state?.bindings.get(ref.key);
      return {
        ...contact(user), key: ref?.key ?? crypto.randomUUID(), position: ref?.position ?? i + 1,
        source: binding?.group.name, pristine: preview && !binding && !this.refTestForm.users[i]().dirty(),
      };
    });
    return { ...state, bindings: state?.bindings ?? new Map(), rows, capacity: this.canAddUsers() ? 200 : 1 };
  }

  protected openGroups(reviewOnly = false): void {
    if (this.features.checking() || !this.canOpenGroups() || this.picker() || (reviewOnly && !this.groupState())) return;
    this.picker.set({ draft: this.rosterDraft(true), revision: this.draftRevision(), reviewOnly });
  }

  protected closeGroups(): void {
    const current = this.picker();
    if (!current) return;
    this.picker.set(null);
    this.focusAfterRender(() => {
      const button = (current.reviewOnly && this.reviewGroupsButton()) || this.groupsButton();
      button?.nativeElement.focus();
    });
  }

  protected applyGroups(selection: GroupRosterSelection): void {
    if (this.features.checking()) return;
    if (!this.pickerValid()) return this.closeGroups();
    const { rows, bindings, resolutions, server } = selection;
    const capacity = this.canAddUsers() ? 200 : 1;
    if (!rows.length || rows.length > capacity ||
        (bindings.size && !groupRosterInput({ ...selection, capacity }, this.sessionMode))) return this.closeGroups();
    this.groupState.set(bindings.size ? {
      rows: rows.map(({ key, position }) => ({ key, position })), bindings, resolutions, server,
    } : null);
    this.refTestModel.update(model => ({ ...model, users: rows.map(contact) }));
    this.closeGroups();
  }

  /** Reindex only the rows that actually remain. A shared email is never a row identifier. */
  private retainRows(rows: readonly RosterCandidate[]): void {
    const state = this.groupState()!;
    const keys = new Set(rows.map(row => row.key));
    const bindings = new Map([...state.bindings].filter(([key]) => keys.has(key)));
    const retained = (problem: { keys: readonly string[] }) => problem.keys.every(key => keys.has(key));
    const server = state.server && {
      ...state.server, rows: state.server.rows.filter(row => keys.has(row.key)),
      problems: state.server.problems.filter(retained),
    };
    this.groupState.set(bindings.size ? {
      rows: rows.map(({ key, position }) => ({ key, position })), bindings, server,
      resolutions: state.resolutions?.filter(item => item.rows.every(row => keys.has(row.key))),
      blocked: state.blocked?.filter(retained),
    } : null);
    this.refTestModel.update(model => ({ ...model, users: rows.length ? rows.map(contact) : emptyForm().users }));
  }

  protected staleRow(index: number): boolean {
    const state = this.groupState();
    return !!state?.blocked?.some(problem => problem.keys.includes(state.rows[index]?.key));
  }

  protected staleGroups(keys: readonly string[]): void {
    this.closeGroups();
    const state = this.groupState();
    if (!state) return;
    const blocked = new Set([...keys, ...state.blocked?.flatMap(problem => problem.keys) ?? []]);
    this.groupState.set({
      rows: state.rows, bindings: state.bindings,
      blocked: [...blocked].map(key => ({ code: 'ROSTER_INVALID_BINDING', keys: [key] })),
    });
    this.refTestModel.update(model => ({
      ...model, users: model.users.map((user, i) => blocked.has(state.rows[i].key) ? emptyForm().users[0] : user),
    }));
    this.editAfterRefusal('roster.stale');
  }

  protected denyGroups(refused = false): void {
    this.closeGroups();
    const state = this.groupState();
    if (state) {
      const pending = !refused && (this.loading() || this.submissionError() === 'examReview.uncertain');
      this.review.set(null);
      this.standaloneReview.set(null);
      this.stopBatch.next();
      this.loading.set(false);
      this.retainRows(this.rosterDraft().rows.filter(row => !state.bindings.has(row.key)));
      if (pending) {
        // A later override revocation or defaults refresh must never reopen the
        // remaining manual rows. Only the list can resolve an uncertain creation now.
        this.submissionError.set(this.sessionMode ? 'groupCreation.checkSessions' : 'scoring.uncertain');
        this.scoringDraft.set(null);
        this.publicationDraft.set(null);
        this.retainedScoring = this.retainedPublication = null;
        this._standaloneCache?.invalidateSchedules();
        return;
      }
    }
    this._bannerService.error(this._translate.instant('roster.unavailable'));
  }

  private refuseRoster(error: RosterRefusal): void {
    const state = this.groupState();
    if (state) {
      if (error.code === 'GROUP_SELECTION_UNAVAILABLE') return this.denyGroups(true);
      if (error.code === 'GROUP_SELECTION_STALE' || !error.problems.length) {
        return this.staleGroups([...state.bindings.keys()]);
      }
      this.groupState.set({ ...state, server: serverReview(this.rosterDraft().rows, error.problems) });
    }
    this.editAfterRefusal(error.code === 'GROUP_SELECTION_STALE' ? 'roster.stale' :
      error.code === 'GROUP_SELECTION_UNAVAILABLE' ? 'roster.unavailable' : 'roster.review');
  }

  constructor() {
    if (this.staff) {
      this._destroyRef.onDestroy(this.staff.onSuspend(() => this.suspend()));
      this._destroyRef.onDestroy(this.staff.onReady(() => {
        if (this.resumeDefaults) this.loadDefaults();
      }));
      this._destroyRef.onDestroy(this.staff.onRetire(() => {
        this._denied.set(true);
        this.clearDraft();
      }));
    }
    this._destroyRef.onDestroy(() => {
      if (this.groupState() || this.picker()) this.clearDraft();
    });
    effect(() => {
      // The server verifies grants before the optional capability refresh. A
      // delayed feature response must never postpone revocation of contacts.
      if (!this.groupGrant()) {
        if (this.groupState() && this.canCreate()) untracked(() => this.denyGroups());
        else if (this.picker()) untracked(() => this.closeGroups());
        return;
      }
      if (this.features.checking()) return;
      if (this.picker() && !this.pickerValid()) untracked(() => this.closeGroups());
      const state = this.groupState();
      if (!state || !this.canCreate()) return;
      // Disabling new work must not destroy the only safe way to recover a committed
      // session receipt. Revoking directory access, however, always removes contacts.
      const recovering = this.sessionMode && (this.loading() || this.submissionError() === 'examReview.uncertain');
      if (!recovering && !this.canImportGroups()) untracked(() => this.denyGroups());
    });
    effect(cleanup => {
      const state = this.groupState();
      if (!state || this.staff?.locked() || this.loading() || this.submissionError() === 'examReview.uncertain') return;
      const entries = [...state.bindings].filter(([key]) => !state.blocked?.some(p => p.keys.includes(key)));
      const expiry = Math.min(...entries.map(([, item]) => Date.parse(item.expiresAtUtc)));
      if (!Number.isFinite(expiry)) return;
      let timer: ReturnType<typeof setTimeout>;
      const check = () => {
        if (state !== this.groupState() || this.loading() || this.submissionError() === 'examReview.uncertain') return;
        const remaining = expiry - Date.now();
        if (remaining > 0) timer = setTimeout(check, Math.min(remaining, 2_147_483_647));
        else this.staleGroups(entries.filter(([, item]) => Date.parse(item.expiresAtUtc) <= Date.now()).map(([key]) => key));
      };
      untracked(check);
      cleanup(() => clearTimeout(timer));
    });
    effect(() => {
      if (!this.canOpenTemplates() && this.templatesOpen()) this.closeTemplates();
    });
    effect(() => {
      if (this.fixedDraft() && !this.configurationAccess().fixed) {
        this.cancelCheck.next();
        this.checkingNumbers.set(false);
        this.editingNumber.set('');
      }
    });
    effect(() => {
      if (!this.canPasteUsers()) this.showImport.set(false);
      if (!this.canPasteQuestions()) this.onQuestionCancel();
    });
    // Permission polls return new arrays even if the grants have not changed.
    let previous: string | undefined;
    effect(() => {
      const current = this._sessions ? this._sessions.creationAccessKey() : this.standaloneSubject();
      const changed = previous !== undefined && current !== previous;
      previous = current;
      const allowed = this.canCreate();
      untracked(() => {
        if (!allowed || changed) this.clearDraft();
        if (allowed) this.loadDefaults();
      });
    });
    effect(() => {
      if (!this.canOverride() && this.scoringDraft()?.override && !this.loading() && !this.uncertainWrite()) {
        untracked(() => this.rejectScoring('REFTEST_SCORING_FORBIDDEN'));
      }
    });
    effect(() => {
      if (!this.canConfigurePublication() && this.publicationDraft()?.override && !this.loading() && !this.uncertainWrite()) {
        untracked(() => this.rejectPublication('REFTEST_PUBLICATION_FORBIDDEN'));
      }
    });
  }

  private suspend(): void {
    if (this.loadingDefaults()) {
      this.resumeDefaults = true;
      this.cancelDefaults.next();
      this.loadingDefaults.set(false);
    }
    this.cancelCheck.next();
    this.checkingNumbers.set(false);
    if (this.loadingQuestions()) {
      this.cancelLookup.next();
      this.loadingQuestions.set(false);
      this.questionImportError.set(true);
    }
    if (!this.loading()) return;

    // The transport sets its dispatch outcome when the old lifetime is aborted,
    // immediately after suspension callbacks. Never replay a standalone batch.
    const revision = this._draftRevision;
    queueMicrotask(() => {
      if (this._destroyRef.destroyed || revision !== this._draftRevision || !this.loading()) return;
      this.loading.set(false);
      this.stopBatch.next();
      if (this.staff?.notice() === 'notSent') return;
      if (this.sessionMode) {
        this.submissionError.set('examReview.uncertain');
      } else {
        this.clearDraft();
        this.submissionError.set('scoring.uncertain');
      }
    });
  }

  protected loadDefaults(): void {
    if (!this.canCreate() || this.loadingDefaults() || this.uncertainWrite()) return;
    this.resumeDefaults = this.staff?.locked() ?? false;
    if (this.resumeDefaults) return;
    const revision = this._draftRevision;
    const inSession = this.sessionMode;
    if (this.scoringDraft()) this.retainedScoring = this.scoringDraft()?.override ?? null;
    if (this.publicationDraft()) this.retainedPublication = this.publicationDraft()?.override ?? null;
    this.scoringDraft.set(null);
    this.publicationDraft.set(null);
    this.loadingDefaults.set(true);
    this._getDefaults.fetch({
      variables: { inSession },
      fetchPolicy: 'no-cache',
      context: { queryDeduplication: false },
    }).pipe(
      first(),
      map(result => result.error ? null : result.data?.examCreationDefaults),
      catchError(() => of(null)),
      takeUntil(this.cancelDefaults),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(defaults => {
      if (revision !== this._draftRevision || inSession !== this.sessionMode || !this.canCreate() || this.uncertainWrite()) return;
      this.loadingDefaults.set(false);
      const publication = newPublicationDraft(defaults?.publication, inSession);
      if (!defaults?.marker || !Number.isInteger(defaults.validitySeconds) || defaults.validitySeconds < 1 ||
          !publication || !validScoringDefaults(defaults.scoring)) return;

      const scoring = newScoringDraft(defaults.scoring);
      if (this.retainedScoring && this.canOverride() && validScoring({ ...scoring, override: this.retainedScoring })) {
        scoring.override = this.retainedScoring;
      }
      if (this.retainedPublication && this.canConfigurePublication() &&
          allowedPublication(publication, this.retainedPublication)) {
        publication.override = this.retainedPublication;
      }
      if ((this.retainedScoring && !scoring.override) || (this.retainedPublication && !publication.override)) {
        this.rulesNeedReview.set(this.requireExplicitCorrections);
      }
      this.retainedScoring = null;
      this.retainedPublication = null;
      this.schedule.update(draft => seedValidity(draft, defaults.validitySeconds));
      const previous = this.defaults();
      this.differences.set(previous ? changedDefaults(previous, defaults) : []);
      this.defaults.set(defaults);
      this.scoringDraft.set(scoring);
      this.publicationDraft.set(publication);
    });
  }

  private rejectDefaults(unavailable: boolean): void {
    this.review.set(null);
    this.standaloneReview.set(null);
    this.submissionError.set('');
    this.defaultsNotice.set(unavailable ? 'creationDefaults.unavailable' : 'creationDefaults.changed');
    this.loadDefaults();
    this.focusAfterRender(() => this.defaultsAlert()?.nativeElement.focus());
  }

  protected changePublication(draft: PublicationDraft): void {
    if (this.loading() || !this.customPublication() || this.submissionError() ||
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
      this.rulesNeedReview.set(this.requireExplicitCorrections);
      this.publicationError.set('publicationCreation.forbidden');
      this.publicationDraft.update(draft => draft && { ...draft, override: null });
    } else {
      this.publicationError.set(code === 'REFTEST_PUBLICATION_STALE'
        ? 'publicationCreation.stale' : 'publicationCreation.invalid');
      this.loadDefaults();
    }
    this.focusAfterRender(() => this._publicationAlert()?.nativeElement.focus());
  }

  private revokePublicationOverride(): void {
    this.canConfigurePublication.set(false);
    this._permissions.refresh();
  }

  protected changeScoring(draft: ScoringDraft): void {
    if (this.loading() || !this.customScoring() || this.submissionError()) return;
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
      this.loadDefaults();
    } else if (code === 'REFTEST_SCORING_FORBIDDEN') {
      this.rulesNeedReview.set(this.requireExplicitCorrections);
      this.scoringError.set('scoring.forbidden');
      const draft = this.scoringDraft();
      if (draft) this.scoringDraft.set(newScoringDraft(draft.defaults));
    } else {
      this.scoringError.set('scoring.invalid');
    }
    this.focusAfterRender(() => this._scoringAlert()?.nativeElement.focus());
  }

  private revokeOverride(): void {
    this.canOverride.set(false);
    this._permissions.refresh();
  }

  private clearDraft(): void {
    this._draftRevision++;
    this.cancelDefaults.next();
    this.resumeDefaults = false;
    this.picker.set(null);
    this.groupState.set(null);
    this.stopBatch.next();
    this.formGeneration.set({ id: this._draftRevision });
    this.requireExplicitCorrections = false;
    this.rulesNeedReview.set(false);
    this.resetFixedDraft();
    this.templatesOpen.set(false);
    this.loading.set(false);
    this.review.set(null);
    this.standaloneReview.set(null);
    this.scoringDraft.set(null);
    this.scoringError.set('');
    this.loadingDefaults.set(false);
    this.defaults.set(null);
    this.retainedScoring = null;
    this.retainedPublication = null;
    this.defaultsNotice.set('');
    this.differences.set([]);
    this.publicationDraft.set(null);
    this.publicationError.set('');
    this.schedule.set(scheduleDraft(undefined, 0));
    this.submissionError.set('');
    this.sessionName.set('');
    this.sessionNameField().reset();
    this.titlePending.set(false);
    this.pendingTitle.set('');
    this.showImport.set(false);
    this.onQuestionCancel();
    this.selectedQuestions.set([]);
    this.refTestModel.set(emptyForm());
    this.refTestForm().reset();
  }

  protected addUser(): void {
    if (!this.canAddUsers() || this.picker()) return;
    const current = this.refTestModel();
    if (this.groupState()) {
      const rows = this.rosterDraft().rows;
      this.retainRows([...rows, { ...emptyForm().users[0], key: crypto.randomUUID(), position: rows.length + 1 }]);
      return;
    }
    this.refTestModel.set({
      ...current,
      users: [...current.users, { firstName: '', lastName: '', email: '' }],
    });
  }

  protected removeUser(index: number): void {
    if (this.picker()) return;
    if (this.groupState()) {
      this.retainRows(this.rosterDraft().rows.filter((_, i) => i !== index));
      return;
    }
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
    if (!this.canPasteUsers() || this.picker()) return;
    this.showImport.update((v) => !v);
  }

  protected toggleQuestionImport(): void {
    if (!this.canPasteQuestions() || this.picker()) return;
    this.showQuestionImport.update((v) => !v);
  }

  protected onTitleInput(event: Event): void {
    if (!(event.target instanceof HTMLInputElement)) return;
    const text = event.target.value;
    this.pendingTitle.set(text);
    if (text === this.refTestModel().title?.name) return;

    // The autocomplete only emits after a selection or an exact lookup on blur.
    // Discard the previous ID immediately, without accepting an unverified new title.
    this.titlePending.set(!!text.trim());
    this.refTestModel.update((model) => ({ ...model, title: null }));
  }

  protected onTitleSelect(title: { id?: string; name: string }): void {
    if (!this.canCreate() || this.features.checking() || (title.id && !this.canSearchTitles())) return;
    this.titlePending.set(false);
    this.pendingTitle.set('');
    const current = this.refTestModel();
    this.refTestModel.set({
      ...current,
      title: title.name ? title : null,
    });
  }

  protected onQuestionSelect(question: { number: string; phrase: Record<string, string> }): void {
    if (!this.canCreate() || this.features.checking() || !this.canSearchQuestions()) return;
    const current = this.selectedQuestions();
    if (!current.some((q) => q.number === question.number)) {
      this.selectedQuestions.set([...current, question]);
      this.updateQuestionNumbersField();
      this.updateRandomQuestionsForEachUserField();
      this.resetQuestionCount();
    }
  }

  protected onQuestionRemove(questionNumber: string): void {
    if (this.checkingNumbers() || (this.fixedDraft() && !this.configurationAccess().fixed)) return;
    if (this.editingNumber() === questionNumber) this.editingNumber.set('');
    this.missingNumbers.update(numbers => numbers.filter(number => number !== questionNumber));
    this.selectedQuestions.update((current) => current.filter((q) => q.number !== questionNumber));
    this.updateQuestionNumbersField();
    this.resetQuestionCount();
  }

  private resetFixedDraft(): void {
    this.cancelCheck.next();
    this.fixedDraft.set(false);
    this.missingNumbers.set([]);
    this.editingNumber.set('');
    this.lookupError.set('');
    this.checkingNumbers.set(false);
  }

  protected chooseRandom(): void {
    if (!this.fixedDraft() || this.selectedQuestions().length || this.checkingNumbers()) return;
    this.resetFixedDraft();
    this.resetQuestionCount();
  }

  /** Resolve the ordered numbers again without any dependency on the shared library. */
  protected checkNumbers(replacement?: string): void {
    if (this.features.checking() || !this.fixedDraft() || !this.canCreate() || !this.configurationAccess().fixed ||
      this.checkingNumbers() || this.loadingQuestions() || this.loading() || this.templatesOpen()) return;
    const current = this.selectedQuestions();
    const edit = this.editingNumber();
    if (!!edit !== (replacement !== undefined) || !current.length) return;
    const numbers = current.map(row => row.number === edit ? replacement!.trim() : row.number);
    if (numbers.some(number => !validSessionText(number) || number.includes(',')) ||
      new Set(numbers).size !== numbers.length || numbers.length > 200) {
      this.lookupError.set('fixedQuestions.invalid');
      return;
    }
    this.checkingNumbers.set(true);
    this.lookupError.set('');
    this._getQuestionsByNumberGQL.fetch({
      variables: { numbers }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    }).pipe(first(), catchError(() => of(null)), takeUntil(this.cancelCheck), takeUntilDestroyed(this._destroyRef))
      .subscribe(result => {
        this.checkingNumbers.set(false);
        if (current !== this.selectedQuestions() || !this.canCreate() || !this.configurationAccess().fixed) return;
        const found = result?.error ? null : result?.data?.questionsByNumber;
        const byNumber = new Map(found?.map(row => [row.number, row]));
        if (!found || byNumber.size !== found.length || found.some(row => !numbers.includes(row.number))) {
          this.lookupError.set('fixedQuestions.unavailable');
          return;
        }
        this.missingNumbers.set(numbers.filter(number => !byNumber.has(number)));
        this.selectedQuestions.set(numbers.map(number => ({
          number, phrase: (byNumber.get(number)?.phrase ?? {}) as Record<string, string>,
        })));
        this.editingNumber.set('');
        this.updateQuestionNumbersField();
      });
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
    if (this.features.checking() || this.picker() || this.loadingQuestions() || !this.canCreate() || !this.canPasteQuestions()) {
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
      .fetch({ variables: { numbers: questionNumbers }, fetchPolicy: 'no-cache' })
      .pipe(
        takeUntil(this.cancelLookup),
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
            this.canPasteQuestions() && this.canCreate()) {
            this.selectedQuestions.update((current) => [...current, ...validQuestions]);
            this.updateQuestionNumbersField();
            this.updateRandomQuestionsForEachUserField();
          }
        }),
        tap(() => {
          if (revision !== this._draftRevision || !this.canPasteQuestions()) return;
          this.loadingQuestions.set(false);
          this.showQuestionImport.set(false);
          this.questionImportError.set(false);
          this._questionImportText = '';
          this.resetQuestionCount();
        }),
        catchError(() => {
          if (revision !== this._draftRevision || !this.canPasteQuestions()) return of([]);
          this.loadingQuestions.set(false);
          this.questionImportError.set(true);
          return of([]);
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();
  }

  protected onUserImport(text: string): void {
    if (this.features.checking() || !this.canCreate() || !this.canPasteUsers() || this.picker()) return;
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
      if (this.groupState()) {
        const rows = rosterRows(this.rosterDraft(true).rows);
        this.retainRows([...rows, ...users.map((user, i) => ({
          ...user, key: crypto.randomUUID(), position: rows.length + i + 1,
        }))]);
        this.showImport.set(false);
        return;
      }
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
    this.cancelLookup.next();
    this.loadingQuestions.set(false);
    this.showQuestionImport.set(false);
    this.questionImportError.set(false);
    this._questionImportText = '';
  }

  protected retryQuestionImport(): void {
    if (this._questionImportText) {
      this.onQuestionImport(this._questionImportText);
    }
  }

  /** Clear only the incompatible choices, never participant rows or other deliberate edits. */
  protected restoreAvailableDefaults(): void {
    if (!this.featureReady() || this.loading() || this.uncertainWrite()) return;
    this.editSession();
    this.rulesNeedReview.set(false);
    if ((this.fixedDraft() && !this.configurationAccess().fixed) ||
      (!this.canChooseQuestions() && this.refTestModel().specificQuestionNumbers)) {
      const keepCount = this.fixedDraft();
      this.resetFixedDraft();
      this.selectedQuestions.set([]);
      this.updateQuestionNumbersField();
      if (!keepCount) this.resetQuestionCount();
      this.updateRandomQuestionsForEachUserField();
    }
    this.refTestModel.update(model => ({
      ...model,
      randomQuestionsForEachUser: model.randomQuestionsForEachUser && this.features.has('IndividualDraw'),
      sendResults: model.sendResults && this.features.has('NewAutoResults'),
    }));
    if (!this.customScoring()) this.scoringDraft.update(draft => draft && { ...draft, override: null });
    if (!this.customPublication()) this.publicationDraft.update(draft => draft && { ...draft, override: null });
    if (this.incompatibleSchedule()) {
      const current = this.schedule();
      const draft = this.features.has('CustomWindows') ? current : scheduleDraft(undefined, this.defaults()?.validitySeconds ?? 0);
      this.schedule.set({
        ...draft,
        mode: current.mode === 'AS_SOON_AS_ELIGIBLE' && this.features.has('NewAutoInvitations') ? current.mode : 'DISABLED',
      });
    }
  }

  protected onSubmit(): void {
    if (this.features.checking() || this.templatesOpen() || this.picker() || this.uncertainWrite()) return;
    const scoring = this.scoringDraft();
    const publication = this.publicationDraft();
    const defaults = this.defaults();
    if (this.loading() || this.loadingQuestions() || !this.canCreate() || this.blocked() || this.review() || this.standaloneReview() ||
      !scoring || !this.validRules() || !publication || !defaults) {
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

    const groupRoster = this.groupState() ? groupRosterInput(this.rosterDraft(), this.sessionMode) : null;
    if (this.groupState() && !groupRoster) return;
    this.rosterRevision = this.draftRevision();
    if (this.sessionMode) {
      if (!this.titlePending()) {
        this.reviewSession(schedule, scoring, publication, groupRoster);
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
        users: formData.users.map(contact),
        ...(groupRoster ? { groupRoster } : {}),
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
        expectedCreationMarker: defaults.marker,
        ...scoringInput(scoring),
        ...publicationInput(publication),
      },
    });
    this.focusAfterRender(() => this._standaloneHeading()?.nativeElement.focus());
  }

  private validForConfirmation(): boolean {
    if (!this.groupState()) return true;
    if (this.canImportGroups() && this.rosterRevision === this.draftRevision() &&
        groupRosterInput(this.rosterDraft(), this.sessionMode)) return true;
    this.editAfterRefusal('roster.review');
    return false;
  }

  /** Do not offer a resend unless the server identified every failed input exactly once. */
  private failedPositions(result: NonNullable<BatchResult>, count: number): Set<number> | null {
    if (result.totalRequested !== count || !Number.isInteger(result.successfullyCreated) ||
        result.successfullyCreated < 0 || !Array.isArray(result.errors) || result.errors.length !== result.failed ||
        result.successfullyCreated + result.failed !== count) return null;
    const indices = new Set<number>();
    for (const error of result.errors) {
      if (!error || !('inputIndex' in error)) return null;
      const index = error.inputIndex;
      if (index === null || !Number.isInteger(index) || index < 0 || index >= count || indices.has(index)) return null;
      indices.add(index);
    }
    return indices;
  }

  protected confirmStandalone(): void {
    const review = this.standaloneReview();
    if (!review || this.features.checking() || this.loading() || !this.canCreate() ||
        !this.validForConfirmation() || this.blocked()) return;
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
    const lifetime = this.staff?.lifetime;
    const current = () => !lifetime?.aborted && revision === this._draftRevision &&
      this.canCreate() && this.standaloneReview() === review;
    const grouped = review.input.groupRoster ? this.rosterDraft().rows : null;
    const options = { fetchPolicy: 'no-cache', variables: { input: review.input } } as const;
    runMutation<BatchMutation, BatchResult>(
      grouped ? this._injector.get(CreateRefTestsFromGroupsGQL).mutate(options).pipe(takeUntil(this.stopBatch))
        : this._createRefTestsGQL.mutate(options).pipe(takeUntil(this.stopBatch)),
      this._destroyRef,
      {
        onStart: () => this.loading.set(true),
        onSuccess: data => {
          if (!current()) return;
          if (data) {
            const failed = grouped && this.failedPositions(data, grouped.length);
            if (grouped && !failed) return;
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
                if (grouped && failed) {
                  this.retainRows(grouped.filter((_, i) => failed.has(i)));
                } else {
                  // The legacy operation still returns one user per failed creation.
                  const users = data.errors.flatMap(error => 'user' in error ? [contact(error.user)] : []);
                  this.refTestModel.update(model => ({ ...model, users }));
                }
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
          if (!current()) return;
          const refusal = grouped && rosterRefusal(err, grouped.map(row => row.key));
          if (refusal) return this.refuseRoster(refusal);
          const codes = CombinedGraphQLErrors.is(err)
            ? err.errors.map(e => e.extensions?.['code']).filter((code): code is string => typeof code === 'string')
            : [];
          if (codes.some(code => code.startsWith('AUTH_'))) {
            this._denied.set(true);
            this._permissions.refresh();
            return;
          }
          if (codes.includes('FEATURE_DISABLED')) {
            this.editAfterRefusal();
            return;
          }
          if (codes.includes('CREATION_DEFAULTS_STALE') || codes.includes('SETTINGS_UNAVAILABLE')) {
            this.rejectDefaults(codes.includes('SETTINGS_UNAVAILABLE'));
            return;
          }
          const questionError = CombinedGraphQLErrors.is(err) && err.errors.length === 1
            ? questionRejections.get(codes[0]) : undefined;
          if (questionError) {
            if (this.fixedDraft()) this.lookupError.set(questionError);
            this.editAfterRefusal(questionError);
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
          if (lifetime?.aborted || revision !== this._draftRevision) return;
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
    if (this.staff?.locked() || !this.canCreate()) return;
    if (this.sessionMode) {
      this._router.navigate(['/exam-sessions']);
      return;
    }
    this._router.navigate(['/ref-tests'], { state: { fromCreate: true } });
  }

  private editAfterRefusal(message = 'featureCreation.incompatible'): void {
    this.review.set(null);
    this.standaloneReview.set(null);
    this.submissionError.set('');
    this._bannerService.error(this._translate.instant(message));
    this.focusAfterRender(() => this._reviewButton()?.nativeElement.focus());
  }

  private reviewSession(schedule: RefTestScheduleInput, scoring: ScoringDraft, publication: PublicationDraft,
    groupRoster: CreateExamSessionInput['groupRoster']): void {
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
      expectedCreationMarker: this.defaults()!.marker,
      ...scoringInput(scoring),
      ...publicationInput(publication),
      ...(groupRoster ? { groupRoster } : {}),
      rows: model.users.map((user, i) => ({
        rowKey: this.groupState()?.rows[i].key ?? crypto.randomUUID(),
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
    if (this.loading() || this.uncertainWrite()) return;
    this.review.set(null);
    this.standaloneReview.set(null);
    this.submissionError.set('');
    this.focusAfterRender(() => this._reviewButton()?.nativeElement.focus());
  }

  protected async confirmSession(): Promise<void> {
    const review = this.review();
    if (!this._sessions || this.features.checking() || !this.canCreate() || !review?.canConfirm || this.loading() ||
      this.offline() || this.submissionError() === 'examSchedule.invalid') {
      return;
    }
    const replay = this.submissionError() === 'examReview.uncertain';
    if (review.input.groupRoster && !this.groupGrant()) return this.denyGroups();
    if (!replay && (!this.validForConfirmation() || this.blocked())) return;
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

    const lifetime = this.staff?.lifetime;
    const current = () => !lifetime?.aborted && !this._destroyRef.destroyed && this.review() === review && this.canCreate();
    this.loading.set(true);
    try {
      // Reuse the exact reviewed snapshot on an uncertain outcome. A new review issues fresh keys.
      const receipt = replay ? await this._sessions.create(review.input, true) : await this._sessions.create(review.input);
      if (!current()) return;
      const opened = await this._router.navigate(['/exam-sessions', receipt.sessionId]);
      if (!current()) return;
      if (opened && this.groupState()) this.clearDraft();
      if (!opened) this.submissionError.set('examReview.uncertain');
    } catch (error) {
      if (!current()) return;
      const code = error instanceof Error ? error.message : '';
      if (code === 'EXAM_SESSION_DENIED') {
        this._denied.set(true);
        this.clearDraft();
      } else if (error instanceof RosterRefusal) {
        this.refuseRoster(error);
      } else if (code === 'FEATURE_DISABLED') {
        this.editAfterRefusal();
      } else if (code === 'CREATION_DEFAULTS_STALE' || code === 'SETTINGS_UNAVAILABLE') {
        this.rejectDefaults(code === 'SETTINGS_UNAVAILABLE');
      } else if (questionRejections.has(code)) {
        if (this.fixedDraft()) this.lookupError.set(questionRejections.get(code)!);
        this.editAfterRefusal(questionRejections.get(code));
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
      if (!this._destroyRef.destroyed && !lifetime?.aborted) this.loading.set(false);
    }
  }

  protected cancel(): void {
    if (this.loading() || this.picker()) return;
    if (this.sessionMode || this.groupState()) this.clearDraft();
    this._router.navigate(['/']);
  }
}

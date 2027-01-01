import { ComponentFixture, TestBed } from '@angular/core/testing';
import { signal, WritableSignal } from '@angular/core';
import { By } from '@angular/platform-browser';
import { ActivatedRoute, provideRouter, Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of, Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  CreateRefTestsFromGroupsGQL,
  CreateRefTestsGQL,
  GetExamCreationDefaultsGQL,
  GetExamCreationDefaultsQuery,
  GetQuestionsByNumberGQL,
  GetRefTestTitlesGQL,
  SearchQuestionsByNumberGQL,
} from '../../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../../auth/models/permissions';
import { Auth } from '../../auth/services/auth';
import { PermissionsService } from '../../auth/services/permissions';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { ExamSessionData, RosterRefusal } from '../../exam-sessions/exam-session-data';
import { RefTestCacheUpdater } from '../services/ref-test-cache-updater';
import { SessionReview } from '../../exam-sessions/exam-session-review';
import { Banner } from '../../services/banner';
import { ScheduleDraft } from '../../shared/components/exam-schedule/schedule-time';
import { CreateRefTests } from './create-ref-tests';
import type { GroupRosterSelection } from './groups/group-roster-adapter';
import { PublicationDraft } from './publication-draft';
import { ScoringDraft } from './scoring-draft';

const defaults = {
  passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0,
  negativeScore: false, penalizeGuessingStrategy: true,
};
const override = {
  passingPercentage: 0, inCorrect: 0, notAnswered: -1,
  negativeScore: false, penalizeGuessingStrategy: true,
};
type CreationDefaults = GetExamCreationDefaultsQuery['examCreationDefaults'];

function snapshot(inSession: boolean, revision = 1): CreationDefaults {
  const publication: CreationDefaults['publication'] = {
    score: 'IMMEDIATE', review: inSession ? 'SESSION_CLOSE' : 'MANUAL', revision,
    scoreModes: inSession ? ['IMMEDIATE', 'MANUAL', 'SESSION_CLOSE'] : ['IMMEDIATE', 'MANUAL'],
    reviewModes: inSession ? ['MANUAL', 'SESSION_CLOSE'] : ['IMMEDIATE', 'MANUAL'],
  };
  return {
    marker: (inSession ? 'session-' : 'standalone-') + revision,
    validitySeconds: 90067, scoring: defaults, publication,
  };
}

const response = (examCreationDefaults: CreationDefaults) => of({ data: { examCreationDefaults } });
const questionRefusals = [
  ['REFTEST_QUESTIONS_INVALID', 'fixedQuestions.invalid'],
  ['REFTEST_QUESTIONS_MISSING', 'fixedQuestions.missing'],
  ['REFTEST_QUESTIONS_UNAVAILABLE', 'fixedQuestions.unavailable'],
] as const;

const memberBinding = {
  group: { id: 'group', name: 'Group', count: 2, version: '9007199254740997' },
  memberId: 'entry', memberVersion: '4', position: 2, expiresAtUtc: '2099-01-01T00:00:00Z',
};

interface ICreateModel {
  users: Array<{ firstName: string; lastName: string; email: string }>;
  title: { id?: string; name: string } | null;
  numberOfQuestions: number;
  randomQuestionsForEachUser: boolean;
  maxTimeInMinutes: number;
  specificQuestionNumbers: string;
  sendResults: boolean;
}

interface IQuestionImportResult {
  data?: {
    questionsByNumber?: Array<{
      number: string;
      phrase?: Record<string, string> | null;
    }> | null;
  };
  error?: unknown;
}

interface ICreateRefTestsHarness {
  refTestModel: WritableSignal<ICreateModel>;
  schedule: WritableSignal<ScheduleDraft>;
  scoringDraft: () => ScoringDraft | null;
  publicationDraft: () => PublicationDraft | null;
  publicationError: () => string;
  changePublication(draft: PublicationDraft): void;
  loadDefaults(): void;
  scoringError: () => string;
  defaultsNotice: () => string;
  submissionError: () => string;
  standaloneReview: () => { scoring: ScoringDraft } | null;
  canOverride: () => boolean;
  changeScoring(draft: ScoringDraft): void;
  confirmStandalone(): void;
  loading: () => boolean;
  loadingQuestions: () => boolean;
  questionImportError: () => boolean;
  showQuestionImport: WritableSignal<boolean>;
  onSubmit(): void;
  onQuestionImport(text: string): void;
  retryQuestionImport(): void;
}

function staffSession() {
  let owner = new AbortController();
  const locked = signal(false);
  const listen = () => {
    const callbacks = new Set<() => void>();
    return {
      register: (callback: () => void) => {
        callbacks.add(callback);
        return () => callbacks.delete(callback);
      },
      notify: () => callbacks.forEach(callback => callback()),
    };
  };
  const suspend = listen();
  const ready = listen();
  const retire = listen();
  return {
    get lifetime() { return owner.signal; },
    locked,
    notice: signal<'notSent' | 'uncertain' | null>(null),
    onSuspend: suspend.register,
    onReady: ready.register,
    onRetire: retire.register,
    pause: () => {
      locked.set(true);
      suspend.notify();
      owner.abort();
    },
    resume: () => {
      owner = new AbortController();
      locked.set(false);
      ready.notify();
    },
    retire: retire.notify,
  };
}

describe('CreateRefTests', () => {
  let staff: ReturnType<typeof staffSession>;
  const canCreate = signal(true);
  const canViewGroups = signal(true);
  const canConfigure = signal(true);
  const user = signal({ sub: 'staff' });
  const canPublishSettings = signal(true);
  const fetchDefaults = vi.fn();
  const invalidateSchedules = vi.fn();
  const shared = { firstName: 'First', lastName: 'Row', email: 'shared@example.invalid' };
  const failed = { ...shared, firstName: 'Second' };
  // Signal forms attach tracking metadata to the model. Only the contact fields belong on the wire.
  const expectedUsers = [shared, failed].map(({ firstName, lastName, email }) => ({ firstName, lastName, email }));
  let mutation = new Subject<unknown>();
  const questionImportResults: Subject<IQuestionImportResult>[] = [];
  const mutate = vi.fn(() => mutation.asObservable());
  const groupedMutation = vi.fn(() => mutation.asObservable());
  const fetchQuestions = vi.fn(() => {
    const result = new Subject<IQuestionImportResult>();
    questionImportResults.push(result);
    return result.asObservable();
  });
  const banner = { error: vi.fn(), success: vi.fn() };

  beforeEach(async () => {
    staff = staffSession();
    user.set({ sub: 'staff' });
    canCreate.set(true);
    canViewGroups.set(true);
    canConfigure.set(true);
    canPublishSettings.set(true);
    fetchDefaults.mockReset().mockImplementation(() => response(snapshot(false)));
    invalidateSchedules.mockClear();
    mutation = new Subject<unknown>();
    questionImportResults.length = 0;
    mutate.mockClear();
    groupedMutation.mockClear();
    fetchQuestions.mockClear();
    banner.error.mockClear();
    banner.success.mockClear();

    TestBed.configureTestingModule({
      imports: [CreateRefTests],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: Auth, useValue: { user, authenticationState: signal({ status: 'authenticated' }), session: staff } },
        { provide: FeatureCapabilities, useValue: { has: () => true } },
        { provide: PermissionsService, useValue: {
          hasPermission: (key: string) => key === Permissions.RefTests.ConfigureScoring ? canConfigure()
            : key === Permissions.ParticipantGroups.View ? canViewGroups()
            : key === Permissions.RefTests.ConfigurePublication ? canPublishSettings() : canCreate(),
          refresh: vi.fn(),
        } },
        { provide: GetExamCreationDefaultsGQL, useValue: { fetch: fetchDefaults } },
        { provide: RefTestCacheUpdater, useValue: { invalidateSchedules } },
        { provide: CreateRefTestsGQL, useValue: { mutate } },
        { provide: CreateRefTestsFromGroupsGQL, useValue: { mutate: groupedMutation } },
        { provide: GetQuestionsByNumberGQL, useValue: { fetch: fetchQuestions } },
        { provide: Banner, useValue: banner },
      ],
    }).overrideComponent(CreateRefTests, { set: { imports: [], template: '' } });
    await TestBed.compileComponents();
  });

  afterEach(() => {
    vi.useRealTimers();
    TestBed.resetTestingModule();
  });

  function render(): { fixture: ComponentFixture<CreateRefTests>; component: ICreateRefTestsHarness } {
    const fixture = TestBed.createComponent(CreateRefTests);
    const component = fixture.componentInstance as unknown as ICreateRefTestsHarness;
    fixture.detectChanges();
    return { fixture, component };
  }

  it('can save only the reusable options with an empty roster, no title and incomplete invitation dates', () => {
    const { fixture } = render();
    const creator = fixture.componentInstance;
    creator['schedule'].update(current => ({ ...current, mode: 'SCHEDULED', immediate: false }));
    expect(creator['templateConfiguration']()).toEqual({
      selection: 'SHARED_RANDOM', numberOfQuestions: 30, maxTimeInMinutes: 60,
      invitationMode: 'SCHEDULED', sendAutomatedResults: false,
    });
    creator['openTemplates']();
    expect(creator['templatesOpen']()).toBe(true);
    creator['onSubmit']();
    expect(creator['standaloneReview']()).toBeNull();
    expect(mutate).not.toHaveBeenCalled();
    creator['closeTemplates']();
    creator['submissionError'].set('scoring.uncertain');
    creator['openTemplates']();
    expect(creator['templatesOpen']()).toBe(false);
  });

  it('treats a malformed question refusal as an uncertain standalone outcome', () => {
    const { component } = prepareStandalone();
    component.onSubmit();
    component.confirmStandalone();
    mutation.error(new CombinedGraphQLErrors({
      errors: [{ message: 'Unknown', extensions: { code: ['REFTEST_QUESTIONS_MISSING'] } }],
    }));
    expect(component.submissionError()).toBe('scoring.uncertain');
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();
  });

  it('requires review, blocks duplicate confirmation and never blindly resends an uncertain batch', () => {
    const { component } = render();
    component.refTestModel.set({
      users: [{ firstName: 'Ada', lastName: 'Lovelace', email: 'ada@example.test' }],
      title: { name: 'Training' },
      numberOfQuestions: 30,
      randomQuestionsForEachUser: false,
      maxTimeInMinutes: 60,
      specificQuestionNumbers: '',
      sendResults: false,
    });

    component.onSubmit();
    component.onSubmit();
    expect(mutate).not.toHaveBeenCalled();
    component.confirmStandalone();
    component.confirmStandalone();

    expect(mutate).toHaveBeenCalledOnce();
    expect(component.loading()).toBe(true);

    mutation.error(new Error('creation failed'));
    expect(component.loading()).toBe(false);
    expect(component.submissionError()).toBe('scoring.uncertain');
    component.onSubmit();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();
  });

  function prepareStandalone() {
    const result = render();
    result.component.refTestModel.update(model => ({
      ...model, title: { name: 'Training' }, users: [shared],
    }));
    return result;
  }

  it.each(['notSent', 'uncertain'] as const)('handles a suspended standalone batch as %s without replay', async outcome => {
    const { component } = prepareStandalone();
    component.onSubmit();
    const review = component.standaloneReview();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();
    staff.pause();
    staff.notice.set(outcome);
    await Promise.resolve();
    expect(mutation.observed).toBe(false);
    expect(component.loading()).toBe(false);
    staff.resume();
    mutation.next({ data: { createRefTests: { createRefTestsResult: {
      totalRequested: 1, successfullyCreated: 1, failed: 0, errors: [],
    } } } });
    expect(component.standaloneReview()).toBe(outcome === 'notSent' ? review : null);
    expect(component.submissionError()).toBe(outcome === 'notSent' ? '' : 'scoring.uncertain');
    expect(mutate).toHaveBeenCalledOnce();
    expect(banner.success).not.toHaveBeenCalled();
    expect(invalidateSchedules).not.toHaveBeenCalled();
  });

  it('cancels a question lookup and clears private inputs immediately on terminal loss', () => {
    const { component } = prepareStandalone();
    component.onQuestionImport('1.1');
    expect(questionImportResults[0].observed).toBe(true);
    staff.pause();
    expect(component.refTestModel().users[0].email).toBe(shared.email);
    expect(questionImportResults[0].observed).toBe(false);
    staff.retire();
    expect(component.refTestModel().users[0].email).toBe('');
    expect(component.refTestModel().title).toBeNull();
    component.retryQuestionImport();
    expect(fetchQuestions).toHaveBeenCalledOnce();
  });

  it('restarts only an interrupted defaults read after verification, preserving edited rows', () => {
    const pending = new Subject<unknown>();
    fetchDefaults.mockReturnValueOnce(pending);
    const { component } = prepareStandalone();
    expect(pending.observed).toBe(true);
    staff.pause();
    expect(pending.observed).toBe(false);
    staff.resume();
    staff.resume();
    expect(fetchDefaults).toHaveBeenCalledTimes(2);
    expect(component.refTestModel().users[0].email).toBe(shared.email);
    expect(mutate).not.toHaveBeenCalled();
  });

  function prepareGroups() {
    const { fixture, component } = prepareStandalone();
    const creator = fixture.componentInstance;
    creator['openGroups']();
    const original = creator['picker']()!.draft.rows[0];
    const rows = [original, { ...failed, key: crypto.randomUUID(), position: 2 }];
    const selection: GroupRosterSelection = {
      rows, bindings: new Map([[rows[1].key, memberBinding]]),
      resolutions: [{ code: 'ROSTER_SHARED_MAILBOX', rows }],
    };
    creator['applyGroups'](selection);
    expect(creator['groupState']()?.bindings.size).toBe(1);
    return { fixture, creator, component, selection };
  }

  it('uses original input indices for a partial batch and recomputes references after manual paste', () => {
    const { creator, component, selection } = prepareGroups();
    component.onSubmit();
    const input = creator['standaloneReview']()!.input;
    expect(input.users).toEqual(expectedUsers);
    expect(input.groupRoster?.bindings).toEqual([{
      inputIndex: 1, groupId: 'group', expectedVersion: memberBinding.group.version,
      memberId: 'entry', expectedMemberVersion: '4',
    }]);
    expect(input.groupRoster?.resolutions?.[0].rows).toEqual([
      { ...expectedUsers[0], inputIndex: 0 }, { ...expectedUsers[1], inputIndex: 1 },
    ]);
    component.confirmStandalone();
    expect(groupedMutation).toHaveBeenCalledOnce();
    expect(mutate).not.toHaveBeenCalled();
    mutation.next({ data: { createRefTests: { createRefTestsResult: {
      totalRequested: 2, failed: 1, successfullyCreated: 1, errors: [{ inputIndex: 1 }],
    } } } });
    mutation.complete();
    expect(component.refTestModel().users).toMatchObject([expectedUsers[1]]);
    expect(creator['groupState']()?.resolutions).toEqual([]);
    creator['addUser']();
    creator['onUserImport']('Third Row third@example.invalid');
    expect(creator['groupState']()?.rows[0].key).toBe(selection.rows[1].key);
    expect(component.refTestModel().users.length).toBe(2);
    component.onSubmit();
    expect(creator['standaloneReview']()!.input.groupRoster?.bindings[0].inputIndex).toBe(0);
  });

  it.each([[null], [-1], [2], [1, 1], [1.5]])('blocks replay for malformed grouped batch failure indices, starting with %s',
    (...indices) => {
      const { component } = prepareGroups();
      component.onSubmit();
      component.confirmStandalone();
      mutation.next({ data: { createRefTests: { createRefTestsResult: {
        totalRequested: 2, failed: indices.length, successfullyCreated: 2 - indices.length,
        errors: indices.map(inputIndex => ({ inputIndex })),
      } } } });
      mutation.complete();
      expect(component.submissionError()).toBe('scoring.uncertain');
      component.onSubmit();
      component.confirmStandalone();
      expect(groupedMutation).toHaveBeenCalledOnce();
      expect(mutate).not.toHaveBeenCalled();
    });

  it('clears only bound participants when access changes and rejects late picker responses', () => {
    const { fixture, creator, component, selection } = prepareGroups();
    creator['openGroups']();
    canViewGroups.set(false);
    fixture.detectChanges();
    expect(creator['picker']()).toBeNull();
    expect(creator['groupState']()).toBeNull();
    expect(component.refTestModel().users).toMatchObject([expectedUsers[0]]);
    canViewGroups.set(true);
    fixture.detectChanges();
    creator['applyGroups'](selection);
    expect(component.refTestModel().users).toMatchObject([expectedUsers[0]]);
    expect(component.refTestModel().title?.name).toBe('Training');
  });

  it('keeps reconciliation locked when directory access disappears mid-write and overrides are revoked later', () => {
    const { fixture, creator, component } = prepareGroups();
    component.changeScoring({ defaults, override });
    component.changePublication({ ...component.publicationDraft()!, override: { score: 'MANUAL', review: 'MANUAL' } });
    component.onSubmit();
    expect(creator['standaloneReview']()!.input).toMatchObject({
      scoringOverride: override, publicationOverride: { score: 'MANUAL', review: 'MANUAL' },
    });
    component.confirmStandalone();
    canViewGroups.set(false);
    fixture.detectChanges();
    expect(component.submissionError()).toBe('scoring.uncertain');
    expect(component.refTestModel().users).toMatchObject([expectedUsers[0]]);
    canConfigure.set(false);
    canPublishSettings.set(false);
    fixture.detectChanges();
    mutation.error(new Error('interrupted'));
    creator['restoreAvailableDefaults']();
    creator['loadDefaults']();
    creator['editSession']();
    component.onSubmit();
    component.confirmStandalone();
    expect(fetchDefaults).toHaveBeenCalledOnce();
    expect(component.submissionError()).toBe('scoring.uncertain');
    expect(mutate).not.toHaveBeenCalled();
    expect(groupedMutation).toHaveBeenCalledOnce();
  });

  it('reopens acknowledgements after local edits and retains the stale position until explicit removal', () => {
    const { creator, component, selection } = prepareGroups();
    component.refTestModel.update(model => ({ ...model, users: [shared, { ...failed, firstName: 'Edited' }] }));
    component.onSubmit();
    expect(component.standaloneReview()).toBeNull();
    expect(creator['groupReviewNeeded']()).toBe(true);
    creator['openGroups'](true);
    expect(creator['picker']()!.draft.bindings.get(selection.rows[1].key)).toBe(memberBinding);
    creator['staleGroups']([selection.rows[1].key]);
    expect(creator['staleRow'](1)).toBe(true);
    expect(component.refTestModel().users[1].email).toBe('');
    creator['removeUser'](1);
    component.onSubmit();
    expect(creator['standaloneReview']()!.input.groupRoster).toBeUndefined();
    expect(creator['standaloneReview']()!.input.users).toEqual([expectedUsers[0]]);
  });

  it('clears private standalone rows and the review when staff switch accounts with identical grants', () => {
    const { fixture, component } = prepareStandalone();
    component.onSubmit();
    expect(component.standaloneReview()).not.toBeNull();
    user.set({ sub: 'other-staff' });
    fixture.detectChanges();
    expect(component.standaloneReview()).toBeNull();
    expect(component.refTestModel().users).toMatchObject([{ firstName: '', lastName: '', email: '' }]);
    expect(component.refTestModel().title).toBeNull();
    component.confirmStandalone();
    expect(mutate).not.toHaveBeenCalled();
  });

  it('blocks both review and creation until the standalone publication defaults are complete', () => {
    fetchDefaults.mockReturnValueOnce(of({ data: {
      examCreationDefaults: { ...snapshot(false), publication: { revision: 1 } },
    } }));
    const { component } = prepareStandalone();
    expect(fetchDefaults).toHaveBeenCalledWith({
      variables: { inSession: false }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    component.onSubmit();
    expect(component.standaloneReview()).toBeNull();
    component.loadDefaults();
    component.onSubmit();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      expectedCreationMarker: 'standalone-1',
      expectedPublicationDefaults: { score: 'IMMEDIATE', review: 'MANUAL', revision: 1 },
      schedule: expect.objectContaining({ validity: 'PT90067S' }),
    }) } });
  });

  it('invalidates standalone review on publication edits and checks the grant again before posting', () => {
    const { component } = prepareStandalone();
    component.onSubmit();
    component.changePublication({ ...component.publicationDraft()!, override: { score: 'MANUAL', review: 'MANUAL' } });
    expect(component.standaloneReview()).toBeNull();
    component.onSubmit();
    canPublishSettings.set(false);
    component.confirmStandalone();
    expect(mutate).not.toHaveBeenCalled();
    expect(component.publicationError()).toBe('publicationCreation.forbidden');
    expect(component.publicationDraft()?.override).toBeNull();
    expect(component.refTestModel().users).toEqual([shared]);
  });

  it.each([
    { marker: '' }, { validitySeconds: 0 }, { validitySeconds: 1.5 },
  ])('does not partially seed a malformed creation snapshot %o', patch => {
    fetchDefaults.mockReturnValueOnce(response({ ...snapshot(false), ...patch }));
    const { component } = prepareStandalone();
    expect(component.scoringDraft()).toBeNull();
    expect(component.publicationDraft()).toBeNull();
    component.onSubmit();
    component.confirmStandalone();
    expect(component.standaloneReview()).toBeNull();
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each(['CREATION_DEFAULTS_STALE', 'SETTINGS_UNAVAILABLE'])(
    'reloads the standalone snapshot on %s and requires an explicit new review', code => {
      const { component } = prepareStandalone();
      expect(component.schedule()).toMatchObject({ days: 1, hours: 1, minutes: 1, seconds: 7 });
      component.changeScoring({ defaults, override });
      const publicationOverride = { score: 'MANUAL', review: 'MANUAL' } as const;
      component.changePublication({ ...component.publicationDraft()!, override: publicationOverride });
      component.onSubmit();
      component.confirmStandalone();
      const next = snapshot(false, 2);
      next.validitySeconds = 172809;
      next.scoring = { ...defaults, passingPercentage: 80 };
      next.publication.review = 'IMMEDIATE';
      fetchDefaults.mockReturnValueOnce(response(next));
      mutation.error(new CombinedGraphQLErrors({ errors: [{ message: 'Rejected', extensions: { code } }] }));
      expect(fetchDefaults).toHaveBeenCalledTimes(2);
      expect(component.defaultsNotice()).toBe(code === 'SETTINGS_UNAVAILABLE'
        ? 'creationDefaults.unavailable' : 'creationDefaults.changed');
      expect(component.standaloneReview()).toBeNull();
      expect(component.refTestModel().users).toEqual([shared]);
      expect(component.schedule()).toMatchObject({ days: 2, hours: 0, minutes: 0, seconds: 9 });
      component.confirmStandalone();
      expect(mutate).toHaveBeenCalledOnce();
      mutation = new Subject<unknown>();
      component.onSubmit();
      component.confirmStandalone();
      expect(mutate).toHaveBeenLastCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
        expectedCreationMarker: next.marker, expectedScoringDefaults: next.scoring, scoringOverride: override,
        expectedPublicationDefaults: { score: 'IMMEDIATE', review: 'IMMEDIATE', revision: 2 }, publicationOverride,
        schedule: expect.objectContaining({ validity: 'PT172809S' }),
      }) } });
    },
  );

  it('requires a new standalone confirmation after a stale publication revision', () => {
    const { component } = prepareStandalone();
    component.changePublication({ ...component.publicationDraft()!, override: { score: 'IMMEDIATE', review: 'IMMEDIATE' } });
    component.onSubmit();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      publicationOverride: { score: 'IMMEDIATE', review: 'IMMEDIATE' },
    }) } });
    fetchDefaults.mockReturnValueOnce(response(snapshot(false, 2)));
    mutation.error(new CombinedGraphQLErrors({
      errors: [{ message: 'Rejected', extensions: { code: 'REFTEST_PUBLICATION_STALE' } }],
    }));
    expect(component.publicationError()).toBe('publicationCreation.stale');
    expect(component.publicationDraft()?.defaults.revision).toBe(2);
    expect(component.publicationDraft()?.override).toEqual({ score: 'IMMEDIATE', review: 'IMMEDIATE' });
    expect(component.standaloneReview()).toBeNull();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();
  });

  it('waits for complete, uncached defaults and lets an ordinary creator retry a failed lookup', () => {
    canConfigure.set(false);
    const pending = new Subject<unknown>();
    fetchDefaults.mockReturnValueOnce(pending).mockReturnValueOnce(of({
      data: { examCreationDefaults: { ...snapshot(false), scoring: { ...defaults, correct: 2 } } },
    }));
    const { component } = prepareStandalone();
    expect(fetchDefaults).toHaveBeenCalledWith({
      variables: { inSession: false }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    component.onSubmit();
    expect(component.standaloneReview()).toBeNull();
    pending.error(new Error('offline'));
    component.loadDefaults();
    component.onSubmit();
    expect(component.standaloneReview()).toBeNull();
    component.loadDefaults();
    component.changeScoring({ defaults, override });
    expect(component.canOverride()).toBe(false);
    component.onSubmit();
    expect(component.standaloneReview()?.scoring).toEqual({ defaults, override: null });
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      expectedScoringDefaults: defaults,
    }) } });
    expect(mutate).not.toHaveBeenCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      scoringOverride: expect.anything(),
    }) } });
  });

  it.each([false, true])('requires fresh review after stale defaults (custom %s)', custom => {
    const { component } = prepareStandalone();
    if (custom) component.changeScoring({ defaults, override });
    component.onSubmit();
    component.confirmStandalone();
    fetchDefaults.mockReturnValueOnce(response({
      ...snapshot(false), marker: 'standalone-2', scoring: { ...defaults, passingPercentage: 80 },
    }));
    mutation.error(new CombinedGraphQLErrors({
      errors: [{ message: 'Rejected', extensions: { code: 'REFTEST_SCORING_STALE' } }],
    }));
    expect(fetchDefaults).toHaveBeenCalledTimes(2);
    expect(component.scoringError()).toBe('scoring.stale');
    expect(component.standaloneReview()).toBeNull();
    expect(component.refTestModel().users).toEqual([shared]);
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();
    mutation = new Subject<unknown>();
    component.onSubmit();
    expect(component.standaloneReview()?.scoring).toEqual({
      defaults: { ...defaults, passingPercentage: 80 }, override: custom ? override : null,
    });
    component.confirmStandalone();
    expect(mutate).toHaveBeenLastCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      expectedCreationMarker: 'standalone-2', expectedScoringDefaults: { ...defaults, passingPercentage: 80 },
      ...(custom ? { scoringOverride: override } : {}),
    }) } });
  });

  it('invalidates standalone review on edit and clears only the override when permission disappears', () => {
    const { component, fixture } = prepareStandalone();
    component.onSubmit();
    component.changeScoring({ defaults, override });
    component.confirmStandalone();
    expect(mutate).not.toHaveBeenCalled();
    component.onSubmit();
    canConfigure.set(false);
    fixture.detectChanges();
    expect(component.scoringError()).toBe('scoring.forbidden');
    expect(component.scoringDraft()).toEqual({ defaults, override: null });
    expect(component.refTestModel().users).toEqual([shared]);
    component.confirmStandalone();
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each(['FORBIDDEN', 'INVALID'])('requires review after a standalone %s rejection', code => {
    const { component } = prepareStandalone();
    component.changeScoring({ defaults, override });
    component.onSubmit();
    component.confirmStandalone();
    mutation.error(new CombinedGraphQLErrors({
      errors: [{ message: 'Rejected', extensions: { code: 'REFTEST_SCORING_' + code } }],
    }));
    expect(component.scoringError()).toBe('scoring.' + code.toLowerCase());
    expect(component.scoringDraft()?.override).toEqual(code === 'FORBIDDEN' ? null : override);
    expect(component.canOverride()).toBe(code !== 'FORBIDDEN');
    expect(component.standaloneReview()).toBeNull();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();
  });

  it('keeps the window without mail, refuses a repeated time without its offset and retains the draft on rejection', () => {
    vi.setSystemTime(new Date('2027-01-01T00:00:00Z'));
    const { component } = render();
    component.refTestModel.update(model => ({
      ...model, title: { name: 'Training' },
      users: [{ firstName: 'First', lastName: 'Row', email: 'row@example.invalid' }],
    }));
    component.schedule.update(draft => ({
      ...draft, immediate: false, opensAt: '2027-10-31T02:30',
    }));
    component.onSubmit();
    expect(mutate).not.toHaveBeenCalled();
    component.schedule.update(draft => ({ ...draft, opensAtOffset: '+01:00' }));
    component.onSubmit();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      sendAutomatedInvitations: false,
      schedule: { mode: 'DISABLED', opensAt: '2027-10-31T02:30:00+01:00',
        validity: 'PT90067S', timeZoneId: 'Europe/Brussels' },
    }) } });
    mutation.error(new CombinedGraphQLErrors({
      errors: [{ message: 'Rejected', extensions: { code: 'REFTEST_SCHEDULE_INVALID' } }],
    }));
    expect(banner.error).toHaveBeenLastCalledWith('examSchedule.invalid');
    expect(component.schedule().opensAtOffset).toBe('+01:00');
    expect(component.refTestModel().title?.name).toBe('Training');
  });

  function submitBatch() {
    const { component, fixture } = render();
    component.refTestModel.update(model => ({
      ...model, title: { name: 'Training' }, users: [shared, failed],
      numberOfQuestions: 2, specificQuestionNumbers: '2.1, 1.4', maxTimeInMinutes: 45,
    }));
    component.schedule.update(draft => ({ ...draft, days: 5, hours: 0, minutes: 0, seconds: 9, mode: 'AS_SOON_AS_ELIGIBLE' }));
    component.onSubmit();
    component.confirmStandalone();
    const partialSuccess = () => {
      mutation.next({ data: { createRefTests: { createRefTestsResult: {
        totalRequested: 2, successfullyCreated: 1, failed: 1, errors: [{ user: failed, errorMessage: 'Failed' }],
      } } } });
      mutation.complete();
    };
    return { component, fixture, partialSuccess };
  }

  it.each(questionRefusals)('retains the whole standalone draft on %s and requires a new review', (code, key) => {
    const { component } = submitBatch();
    const before = component.refTestModel();
    mutation.error(new CombinedGraphQLErrors({ errors: [{ message: 'untrusted text', extensions: { code } }] }));
    expect(banner.error).toHaveBeenCalledWith(key);
    expect(component.standaloneReview()).toBeNull();
    expect(component.submissionError()).toBe('');
    expect(component.refTestModel()).toEqual(before);
    expect(component.schedule()).toMatchObject({ days: 5, mode: 'AS_SOON_AS_ELIGIBLE' });
    expect(invalidateSchedules).not.toHaveBeenCalled();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledOnce();

    mutation = new Subject<unknown>();
    component.refTestModel.update(model => ({ ...model, specificQuestionNumbers: '2.1, 1.5' }));
    component.onSubmit();
    component.confirmStandalone();
    expect(mutate).toHaveBeenCalledTimes(2);
    expect(mutate).toHaveBeenLastCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      users: expectedUsers, specificQuestionNumbers: ['2.1', '1.5'], maxTimeInMinutes: 45,
    }) } });
  });

  it('keeps only unsuccessful rows and preserves their questions, duration and schedule', () => {
    const { component, partialSuccess } = submitBatch();
    partialSuccess();
    expect(invalidateSchedules).toHaveBeenCalledTimes(1);
    expect(component.refTestModel()).toMatchObject({
      users: [failed], numberOfQuestions: 2, specificQuestionNumbers: '2.1, 1.4', maxTimeInMinutes: 45,
    });
    expect(component.schedule()).toMatchObject({ days: 5, mode: 'AS_SOON_AS_ELIGIBLE' });
    component.onSubmit();
    component.confirmStandalone();
    expect(mutate).toHaveBeenLastCalledWith({ fetchPolicy: 'no-cache', variables: { input: expect.objectContaining({
      users: [expect.objectContaining({ firstName: 'Second', lastName: 'Row', email: 'shared@example.invalid' })],
      specificQuestionNumbers: ['2.1', '1.4'], maxTimeInMinutes: 45,
      schedule: expect.objectContaining({ mode: 'AS_SOON_AS_ELIGIBLE', validity: 'PT432009S' }),
    }) } });
  });

  it('clears the standalone draft on access loss and ignores a late partial response after restoration', () => {
    const { component, fixture, partialSuccess } = submitBatch();
    canCreate.set(false);
    fixture.detectChanges();
    expect(component.refTestModel().title).toBeNull();
    expect(component.schedule().mode).toBe('DISABLED');
    canCreate.set(true);
    fixture.detectChanges();
    partialSuccess();
    expect(component.refTestModel().users).toMatchObject([{ firstName: '', lastName: '', email: '' }]);
    expect(banner.success).not.toHaveBeenCalled();
    expect(mutate).toHaveBeenCalledOnce();
  });

  it('shows question lookup failures and retries the retained import', () => {
    const { component } = render();
    component.showQuestionImport.set(true);
    component.onQuestionImport('1.1, 2.2');

    expect(component.loadingQuestions()).toBe(true);
    questionImportResults[0].next({ error: new Error('lookup failed') });
    expect(component.loadingQuestions()).toBe(false);
    expect(component.questionImportError()).toBe(true);

    component.retryQuestionImport();
    expect(fetchQuestions).toHaveBeenCalledTimes(2);
    expect(fetchQuestions).toHaveBeenLastCalledWith({
      variables: { numbers: ['1.1', '2.2'] }, fetchPolicy: 'no-cache',
    });
    questionImportResults[1].next({
      data: { questionsByNumber: [{ number: '1.1', phrase: { en: 'Question' } }] },
    });

    expect(component.questionImportError()).toBe(false);
    expect(component.showQuestionImport()).toBe(false);
  });
});

describe('CreateRefTests review screens', () => {
  const first = { firstName: 'First', lastName: 'One', email: 'row1@example.test' };
  const second = { firstName: 'Second', lastName: 'Two', email: 'row2@example.test' };

  function render(withTitles = false, examSession = true) {
    const staff = staffSession();
    const create = vi.fn().mockResolvedValue({ sessionId: 'session' });
    const banner = { error: vi.fn() };
    const fetchDefaults = vi.fn(() => response(snapshot(examSession)));
    const canConfigure = signal(false);
    const canPublishSettings = signal(false);
    const accessKey = signal('staff');
    const groupAccess = signal(false);
    const groupsEnabled = signal(true);
    const online = signal(true);
    const result = new Subject<unknown>();
    const mutate = vi.fn(() => result);
    TestBed.configureTestingModule({
      imports: [CreateRefTests],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: ActivatedRoute, useValue: { snapshot: { data: { examSession } } } },
        { provide: Auth, useValue: { user: signal({ sub: 'staff' }), authenticationState: signal({ status: 'authenticated' }) } },
        { provide: FeatureCapabilities, useValue: {
          has: (key: string) => key !== 'ImportParticipantGroups' || groupsEnabled(),
        } },
        { provide: RefTestCacheUpdater, useValue: { invalidateSchedules: vi.fn() } },
        { provide: SearchQuestionsByNumberGQL, useValue: {} },
        { provide: ExamSessionData, useValue: { create, accessKey, creationAccessKey: accessKey, online, staff } },
        { provide: GetExamCreationDefaultsGQL, useValue: { fetch: fetchDefaults } },
        { provide: PermissionsService, useValue: {
          refresh: vi.fn(),
          hasPermission: (key: string) => ExamSessionAccess.create.some((p) => p === key) ||
            (groupAccess() && key === Permissions.ParticipantGroups.View) ||
            (canConfigure() && key === Permissions.RefTests.ConfigureScoring) ||
            (canPublishSettings() && key === Permissions.RefTests.ConfigurePublication) ||
            (withTitles && key === Permissions.RefTests.ViewTitles),
        } },
        { provide: CreateRefTestsGQL, useValue: { mutate } },
        { provide: GetQuestionsByNumberGQL, useValue: {} },
        { provide: GetRefTestTitlesGQL, useValue: {} },
        { provide: Banner, useValue: banner },
      ],
    });
    TestBed.inject(TranslateService).use('en');
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(CreateRefTests);
    const element = fixture.nativeElement as HTMLElement;
    const component = fixture.componentInstance as unknown as ICreateRefTestsHarness & {
      sessionName: WritableSignal<string>;
      review: () => SessionReview | null;
      editSession(): void;
      confirmSession(): Promise<void>;
      cancel(): void;
      onUserImport(text: string): void;
    };
    fixture.detectChanges();
    component.sessionName.set(' Morning ');
    component.refTestModel.update((model) => ({
      ...model, title: { name: 'Training' }, users: [first, second],
    }));
    fixture.detectChanges();
    return { fixture, element, component, create, navigate, mutate, result, accessKey, online, banner, staff,
      canConfigure, canPublishSettings, fetchDefaults, groupAccess, groupsEnabled };
  }

  it.each([false, true])('recovers a grouped receipt unless directory permission is revoked (%s)', async revoked => {
    const { fixture, component, create, groupAccess, groupsEnabled, canConfigure, canPublishSettings, fetchDefaults } = render();
    groupAccess.set(true);
    canConfigure.set(true);
    canPublishSettings.set(true);
    component.changeScoring({ defaults, override });
    component.changePublication({ ...component.publicationDraft()!, override: { score: 'MANUAL', review: 'MANUAL' } });
    const creator = fixture.componentInstance;
    creator['openGroups']();
    const rows = creator['picker']()!.draft.rows;
    creator['applyGroups']({ rows, bindings: new Map([[rows[1].key, memberBinding]]), resolutions: [] });
    component.onSubmit();
    const input = component.review()!.input;
    expect(input.groupRoster?.bindings[0].rowKey).toBe(rows[1].key);
    expect(input).toMatchObject({
      scoringOverride: override, publicationOverride: { score: 'MANUAL', review: 'MANUAL' },
    });
    expect(input.rows[1]).toEqual({
      firstName: second.firstName, lastName: second.lastName, email: second.email, rowKey: rows[1].key,
    });
    create.mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'));
    await component.confirmSession();
    expect(component.submissionError()).toBe('examReview.uncertain');
    groupsEnabled.set(false);
    if (revoked) {
      groupAccess.set(false);
      fixture.detectChanges();
      expect(component.submissionError()).toBe('groupCreation.checkSessions');
      canConfigure.set(false);
      canPublishSettings.set(false);
      fixture.detectChanges();
      component.loadDefaults();
      creator['restoreAvailableDefaults']();
      component.editSession();
      component.onSubmit();
      expect(fetchDefaults).toHaveBeenCalledOnce();
    }
    fixture.detectChanges();
    await component.confirmSession();
    if (revoked) {
      expect(create).toHaveBeenCalledOnce();
      expect(component.review()).toBeNull();
      expect(component.submissionError()).toBe('groupCreation.checkSessions');
      expect(component.refTestModel().users).toMatchObject([{
        firstName: first.firstName, lastName: first.lastName, email: first.email,
      }]);
      expect(creator['groupState']()).toBeNull();
    } else {
      expect(create).toHaveBeenCalledTimes(2);
      expect(create).toHaveBeenLastCalledWith(input, true);
      expect(creator['groupState']()).toBeNull();
      expect(component.refTestModel().users[0].email).toBe('');
    }
  });

  it.each(['GROUP_SELECTION_STALE', 'GROUP_SELECTION_UNAVAILABLE', 'ROSTER_REVIEW_REQUIRED'] as const)(
    'returns to editing after a definite %s without repeating creation', async code => {
      const { component, fixture, create } = render();
      component.onSubmit();
      const request = component.review()!.input.requestId;
      create.mockRejectedValueOnce(new RosterRefusal(code));
      await component.confirmSession();
      await fixture.whenStable();
      expect(component.review()).toBeNull();
      expect(component.submissionError()).toBe('');
      expect(create).toHaveBeenCalledOnce();
      component.onSubmit();
      expect(component.review()!.input.requestId).not.toBe(request);
    },
  );

  it('resets the session publication review and issues fresh keys when defaults change', async () => {
    const { component, fixture, create, element, fetchDefaults } = render();
    expect(fetchDefaults).toHaveBeenCalledWith({
      variables: { inSession: true }, fetchPolicy: 'no-cache', context: { queryDeduplication: false },
    });
    expect(element.querySelector('app-publication-settings select')).toBeNull();
    component.onSubmit();
    const original = component.review()!.input;
    expect(original.publicationOverride).toBeUndefined();
    fetchDefaults.mockReturnValueOnce(response(snapshot(true, 2)));
    create.mockRejectedValueOnce(new Error('REFTEST_PUBLICATION_STALE'));
    await component.confirmSession();
    await fixture.whenStable();
    expect(document.activeElement?.textContent).toContain('publicationCreation.stale');
    expect(component.review()).toBeNull();
    await component.confirmSession();
    expect(create).toHaveBeenCalledOnce();
    component.onSubmit();
    const next = component.review()!.input;
    expect(next.requestId).not.toBe(original.requestId);
    expect(next.expectedCreationMarker).toBe('session-2');
    expect(next.expectedPublicationDefaults).toEqual({ score: 'IMMEDIATE', review: 'SESSION_CLOSE', revision: 2 });
  });

  it('preserves the reviewed session request while a lost override grant blocks an uncertain retry', async () => {
    const { component, fixture, create, element, canPublishSettings } = render();
    canPublishSettings.set(true);
    await fixture.whenStable();
    const score = element.querySelector<HTMLSelectElement>('select[name=scorePublication]')!;
    score.value = 'MANUAL';
    score.dispatchEvent(new Event('change'));
    component.onSubmit();
    const original = component.review()!.input;
    expect(original.publicationOverride).toEqual({ score: 'MANUAL', review: 'SESSION_CLOSE' });
    create.mockRejectedValueOnce(new Error('offline'));
    await component.confirmSession();
    canPublishSettings.set(false);
    await fixture.whenStable();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('publicationCreation.replayDenied');
    await component.confirmSession();
    expect(create).toHaveBeenCalledOnce();
    canPublishSettings.set(true);
    await fixture.whenStable();
    await component.confirmSession();
    expect(create).toHaveBeenCalledTimes(2);
    expect(create).toHaveBeenLastCalledWith(original, true);
  });

  it.each(['CREATION_DEFAULTS_STALE', 'SETTINGS_UNAVAILABLE'])(
    'preserves an edited session window through %s, showing differences before fresh confirmation', async code => {
      const { component, fixture, create, fetchDefaults, canConfigure, canPublishSettings } = render();
      canConfigure.set(true);
      canPublishSettings.set(true);
      await fixture.whenStable();
      component.changeScoring({ defaults, override });
      const publicationOverride = { score: 'MANUAL', review: 'MANUAL' } as const;
      component.changePublication({ ...component.publicationDraft()!, override: publicationOverride });
      component.schedule.update(draft => ({ ...draft, seconds: 17, defaultValiditySeconds: null }));
      component.onSubmit();
      const original = component.review()!.input;
      expect(original.expectedCreationMarker).toBe('session-1');
      expect(original.schedule?.validity).toBe('PT90077S');
      create.mockRejectedValueOnce(new Error(code));
      const next = snapshot(true, 2);
      next.validitySeconds = 172809;
      next.scoring = { ...defaults, passingPercentage: 80 };
      next.publication.review = 'MANUAL';
      fetchDefaults.mockReturnValueOnce(response(next));
      await component.confirmSession();
      await fixture.whenStable();
      expect(component.review()).toBeNull();
      expect(document.activeElement?.textContent).toContain(code === 'SETTINGS_UNAVAILABLE'
        ? 'creationDefaults.unavailable' : 'creationDefaults.changed');
      expect(document.activeElement?.textContent).toContain('creationDefaults.validity');
      expect(document.activeElement?.textContent).toContain('scoring.threshold');
      expect(document.activeElement?.textContent).toContain('publicationPanel.review');
      expect(component.refTestModel().users).toEqual([first, second]);
      await component.confirmSession();
      expect(create).toHaveBeenCalledOnce();
      component.onSubmit();
      const reviewed = component.review()!.input;
      expect(reviewed.requestId).not.toBe(original.requestId);
      expect(reviewed).toMatchObject({
        expectedCreationMarker: 'session-2', expectedScoringDefaults: next.scoring, scoringOverride: override,
        expectedPublicationDefaults: { score: 'IMMEDIATE', review: 'MANUAL', revision: 2 }, publicationOverride,
        schedule: { validity: 'PT90077S' },
      });
      await component.confirmSession();
      expect(create).toHaveBeenLastCalledWith(reviewed);
    },
  );

  it('keeps an absolute Brussels deadline after creation defaults change', async () => {
    const { component, create, fetchDefaults } = render();
    component.schedule.update(draft => ({
      ...draft, fixed: true, immediate: false, opensAt: '2030-03-29T11:25', startBefore: '2030-04-05T11:25',
    }));
    component.onSubmit();
    create.mockRejectedValueOnce(new Error('CREATION_DEFAULTS_STALE'));
    fetchDefaults.mockReturnValueOnce(response({ ...snapshot(true, 2), validitySeconds: 172809 }));
    await component.confirmSession();
    component.onSubmit();
    const next = component.review()!.input;
    expect(next.expectedCreationMarker).toBe('session-2');
    expect(next.schedule).toMatchObject({
      opensAt: '2030-03-29T11:25:00+01:00', startBefore: '2030-04-05T11:25:00+02:00',
    });
    expect(next.schedule).not.toHaveProperty('validity');
  });

  it('reviews standalone scoring, restores title and focus on edit and offers no blind retry', async () => {
    const { fixture, element, mutate, result, navigate } = render(true, false);
    const click = (selector: string) => {
      element.querySelector<HTMLButtonElement>(selector)!.click();
      fixture.detectChanges();
    };
    click('button[type=submit]');
    await fixture.whenStable();
    expect(document.activeElement).toBe(element.querySelector('#review-heading'));
    expect(element.querySelector('app-scoring-settings')?.textContent).toContain('70');
    expect(element.querySelector('app-scoring-settings input')).toBeNull();
    expect(mutate).not.toHaveBeenCalled();
    click('#edit-tests');
    await fixture.whenStable();
    expect(document.activeElement).toBe(element.querySelector('button[type=submit]'));
    expect(element.querySelector<HTMLInputElement>('#title-autocomplete-input')?.value).toBe('Training');
    click('button[type=submit]');
    click('#confirm-tests');
    result.error(new Error('offline'));
    fixture.detectChanges();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('scoring.uncertain');
    expect(element.querySelector('#confirm-tests, form')).toBeNull();
    click('button');
    expect(navigate).toHaveBeenCalledWith(['/ref-tests'], { state: { fromCreate: true } });
    expect(mutate).toHaveBeenCalledOnce();
  });

  it('reviews without writes, restores focus on back and discards old keys after edits', () => {
    const { fixture, element, component, create, navigate, mutate } = render();
    expect(element.querySelector('app-title-autocomplete')).toBeNull();
    expect(element.querySelector('app-question-search-autocomplete')).toBeNull();
    const name = element.querySelector<HTMLInputElement>('#session-name')!;
    expect(name.labels?.[0].textContent).toContain('examReview.name');
    expect(name.getAttribute('aria-describedby')).toBe('session-name-hint');
    expect(element.querySelector('#session-name-hint')?.textContent).toContain('examReview.nameHint');
    element.querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    fixture.detectChanges();
    const original = component.review()!.input;
    expect(original.name).toBe('Morning');
    expect(original.rows.map((r) => r.email)).toEqual([first.email, second.email]);
    expect(original.selection).toBe('SHARED_RANDOM');
    expect(element.textContent).toContain('examReview.approval');
    expect(document.activeElement?.id).toBe('review-heading');
    element.querySelector<HTMLButtonElement>('app-exam-session-review button')!.click();
    fixture.detectChanges();
    expect(document.activeElement).toBe(element.querySelector('button[type=submit]'));
    expect(element.querySelector<HTMLInputElement>('#session-name')?.value.trim()).toBe('Morning');
    expect(element.querySelector<HTMLInputElement>('#session-title')?.value).toBe('Training');
    component.sessionName.set('Evening');
    component.onSubmit();
    const next = component.review()!.input;
    expect(next.requestId).not.toBe(original.requestId);
    expect(next.rows[0].rowKey).not.toBe(original.rows[0].rowKey);
    component.cancel();
    expect(navigate).toHaveBeenCalledWith(['/']);
    expect(create).not.toHaveBeenCalled();
    expect(mutate).not.toHaveBeenCalled();
  });

  it('discards the previous title ID immediately and waits for a verified replacement', () => {
    const { fixture, element, component, create } = render(true);
    component.refTestModel.update((m) => ({ ...m, title: { id: 'existing', name: 'Training' } }));
    fixture.detectChanges();
    const title = element.querySelector<HTMLInputElement>('#title-autocomplete-input')!;
    const submit = element.querySelector<HTMLButtonElement>('button[type=submit]')!;
    title.value = 'New title';
    title.dispatchEvent(new Event('input', { bubbles: true }));
    submit.click();
    fixture.detectChanges();
    expect(component.review()).toBeNull();
    expect(component.refTestModel().title).toBeNull();
    expect(title.value).toBe('New title');
    expect(submit.getAttribute('aria-disabled')).toBe('true');

    fixture.debugElement.query(By.css('app-title-autocomplete'))
      .triggerEventHandler('selectTitle', { name: 'New title' });
    fixture.detectChanges();
    submit.click();
    expect(component.review()?.input.title).toEqual({ name: 'New title' });
    expect(create).not.toHaveBeenCalled();
  });

  it('never restores a previous title after clearing the autocomplete manually', async () => {
    const { element, component, create } = render(true);
    const title = element.querySelector<HTMLInputElement>('#title-autocomplete-input')!;
    title.value = '';
    title.dispatchEvent(new Event('input', { bubbles: true }));
    component.onSubmit();
    expect(component.review()?.titleName).toBe('');
    expect(component.review()?.canConfirm).toBe(false);
    await component.confirmSession();
    expect(create).not.toHaveBeenCalled();
  });

  it.each([false, true])('refreshes session rules without resubmitting after a stale review (custom %s)', async custom => {
    const { component, create, fetchDefaults, canConfigure, fixture, element } = render();
    if (custom) {
      canConfigure.set(true);
      component.changeScoring({ defaults, override });
    }
    component.onSubmit();
    const original = component.review()!.input;
    expect(original.expectedScoringDefaults).toEqual(defaults);
    if (custom) expect(original.scoringOverride).toEqual(override);
    else expect(original).not.toHaveProperty('scoringOverride');
    create.mockRejectedValueOnce(new Error('REFTEST_SCORING_STALE'));
    fetchDefaults.mockReturnValueOnce(response({
      ...snapshot(true), marker: 'session-2', scoring: { ...defaults, passingPercentage: 80 },
    }));
    await component.confirmSession();
    fixture.detectChanges();
    expect(component.review()).toBeNull();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('scoring.stale');
    expect(component.refTestModel().users).toEqual([first, second]);
    await component.confirmSession();
    expect(create).toHaveBeenCalledOnce();
    component.onSubmit();
    expect(component.review()!.input.requestId).not.toBe(original.requestId);
    expect(component.review()!.input.expectedScoringDefaults).toEqual({ ...defaults, passingPercentage: 80 });
    expect(component.review()!.input.scoringOverride).toEqual(custom ? override : undefined);
  });

  it('removes a forbidden session override without submitting defaults or losing the roster', async () => {
    const { component, create, canConfigure, fixture } = render();
    canConfigure.set(true);
    component.changeScoring({ defaults, override });
    component.onSubmit();
    create.mockRejectedValueOnce(new Error('REFTEST_SCORING_FORBIDDEN'));
    await component.confirmSession();
    fixture.detectChanges();
    expect(component.canOverride()).toBe(false);
    expect(component.review()).toBeNull();
    expect(component.scoringError()).toBe('scoring.forbidden');
    expect(component.refTestModel().users).toEqual([first, second]);
    await component.confirmSession();
    expect(create).toHaveBeenCalledOnce();
    component.onSubmit();
    expect(component.review()!.input).not.toHaveProperty('scoringOverride');
    expect(component.review()!.input.expectedScoringDefaults).toEqual(defaults);
  });

  it('keeps the exact uncertain session locked until scoring permission returns', async () => {
    const { component, create, canConfigure, fixture, element } = render();
    canConfigure.set(true);
    component.changeScoring({ defaults, override });
    component.onSubmit();
    const original = component.review()!.input;
    create.mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'));
    await component.confirmSession();
    canConfigure.set(false);
    fixture.detectChanges();
    expect(element.querySelector('[role=alert]')?.textContent).toContain('scoring.replayDenied');
    component.changeScoring({ defaults, override: null });
    component.editSession();
    await component.confirmSession();
    expect(create).toHaveBeenCalledOnce();
    canConfigure.set(true);
    fixture.detectChanges();
    await component.confirmSession();
    expect(create.mock.calls[1][0]).toBe(original);
    expect(original.scoringOverride).toEqual(override);
  });

  it('ignores repeated confirmation and reconciles a lost response using the identical submission', async () => {
    const { component, create, navigate, mutate, fixture, element, fetchDefaults } = render();
    create.mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'));
    component.refTestModel.update((model) => ({
      ...model, title: { name: 'Training', id: 'existing' }, randomQuestionsForEachUser: true,
    }));
    component.onSubmit();
    const input = component.review()!.input;
    expect(input.selection).toBe('RANDOM_PER_PARTICIPANT');
    expect(input.expectedCreationMarker).toBe('session-1');
    expect(input.schedule?.validity).toBe('PT90067S');
    expect(input.title).toEqual({ id: 'existing' });
    const pending = component.confirmSession();
    await component.confirmSession();
    await pending;
    fixture.detectChanges();
    expect(create).toHaveBeenCalledTimes(1);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('examReview.uncertain');
    component.editSession();
    await component.confirmSession();
    expect(create).toHaveBeenCalledTimes(2);
    expect(create.mock.calls[0][0]).toBe(input);
    expect(create.mock.calls[1][0]).toBe(input);
    expect(fetchDefaults).toHaveBeenCalledOnce();
    expect(navigate).toHaveBeenCalledWith(['/exam-sessions', 'session']);
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each([false, true])('fences a delayed session receipt and its request keys after retirement = %s', async retired => {
    const { component, create, navigate, staff } = render();
    let acknowledge!: () => void;
    create.mockReturnValueOnce(new Promise(resolve => {
      acknowledge = () => resolve({ sessionId: 'earlier-session' });
    }));
    component.onSubmit();
    const input = component.review()!.input;
    const result = component.confirmSession();
    staff.pause();
    staff.notice.set('uncertain');
    if (retired) staff.retire();
    await Promise.resolve();
    acknowledge();
    await result;
    expect(navigate).not.toHaveBeenCalled();
    expect(create).toHaveBeenCalledOnce();
    expect(component.loading()).toBe(false);
    if (retired) {
      expect(component.review()).toBeNull();
      expect(component.sessionName()).toBe('');
      await component.confirmSession();
      expect(create).toHaveBeenCalledOnce();
    } else {
      staff.resume();
      expect(component.review()!.input).toBe(input);
      expect(component.submissionError()).toBe('examReview.uncertain');
      expect(create).toHaveBeenCalledOnce();
      await component.confirmSession();
      expect(create).toHaveBeenLastCalledWith(input, true);
    }
  });

  it.each(questionRefusals)('reopens the session draft after %s and issues new keys for a correction', async (code, key) => {
    const { component, create, navigate, banner } = render();
    component.refTestModel.update(model => ({ ...model, specificQuestionNumbers: '2.1, 1.4', numberOfQuestions: 2 }));
    component.onSubmit();
    const original = component.review()!.input;
    create.mockRejectedValueOnce(new Error(code));
    await component.confirmSession();
    expect(banner.error).toHaveBeenCalledWith(key);
    expect(component.review()).toBeNull();
    expect(component.submissionError()).toBe('');
    expect(component.refTestModel()).toMatchObject({ users: [first, second], specificQuestionNumbers: '2.1, 1.4' });
    expect(navigate).not.toHaveBeenCalled();
    await component.confirmSession();
    expect(create).toHaveBeenCalledOnce();

    component.refTestModel.update(model => ({ ...model, specificQuestionNumbers: '2.1, 1.5' }));
    component.onSubmit();
    const corrected = component.review()!.input;
    expect(corrected.requestId).not.toBe(original.requestId);
    expect(corrected.rows[0].rowKey).not.toBe(original.rows[0].rowKey);
    expect(corrected.specificQuestionNumbers).toEqual(['2.1', '1.5']);
    await component.confirmSession();
    expect(create).toHaveBeenLastCalledWith(corrected);
    expect(navigate).toHaveBeenCalledWith(['/exam-sessions', 'session']);
  });

  it('preserves fixed question order and keeps invitation, opening and exclusive deadline separate', () => {
    const { component } = render();
    component.refTestModel.update((model) => ({
      ...model, specificQuestionNumbers: '2.1, 1.4', numberOfQuestions: 2,
      sendResults: true,
    }));
    component.schedule.update(draft => ({
      ...draft, mode: 'SCHEDULED', immediate: false, fixed: true,
      invitationAt: '2030-03-19T11:25', opensAt: '2030-03-29T11:25', startBefore: '2030-04-05T11:25',
    }));
    component.onSubmit();
    expect(component.review()?.input).toMatchObject({
      selection: 'FIXED', specificQuestionNumbers: ['2.1', '1.4'],
      sendAutomatedInvitations: true, sendAutomatedResults: true,
      schedule: { invitationAt: '2030-03-19T11:25:00+01:00', opensAt: '2030-03-29T11:25:00+01:00',
        startBefore: '2030-04-05T11:25:00+02:00', mode: 'SCHEDULED', timeZoneId: 'Europe/Brussels' },
    });
    expect(component.review()?.input).not.toHaveProperty('scheduledAt');
    expect(component.review()?.input.schedule).not.toHaveProperty('validity');
  });

  it('keeps the session opening with mail off and allows editing after a rejected schedule', async () => {
    const { component, create, fixture, element } = render();
    create.mockRejectedValueOnce(new Error('REFTEST_SCHEDULE_INVALID'));
    component.schedule.update(draft => ({
      ...draft, immediate: false, opensAt: '2030-01-03T11:25',
    }));
    component.onSubmit();
    await component.confirmSession();
    fixture.detectChanges();
    expect(create.mock.calls[0][0]).toMatchObject({
      sendAutomatedInvitations: false,
      schedule: { mode: 'DISABLED', timeZoneId: 'Europe/Brussels', opensAt: '2030-01-03T11:25:00+01:00' },
    });
    expect(element.textContent).toContain('examSchedule.invalid');
    component.editSession();
    expect(component.schedule().opensAt).toBe('2030-01-03T11:25');
  });

  it('requires a new review if the chosen opening elapses before confirmation', async () => {
    try {
      vi.setSystemTime(new Date('2030-01-03T10:24:59Z'));
      const { component, create, fixture, element } = render();
      component.schedule.update(draft => ({
        ...draft, immediate: false, opensAt: '2030-01-03T11:25',
      }));
      component.onSubmit();
      expect(component.review()?.canConfirm).toBe(true);
      vi.setSystemTime(new Date('2030-01-03T10:25:01Z'));
      await component.confirmSession();
      fixture.detectChanges();
      expect(create).not.toHaveBeenCalled();
      expect(element.textContent).toContain('examSchedule.invalid');
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows row validation in the review even when the browser considers an email invalid', async () => {
    const { fixture, element, component, create } = render();
    component.refTestModel.update((m) => ({
      ...m, users: [{ ...first, email: 'invalid' }, second],
    }));
    fixture.detectChanges();
    expect(element.querySelector('form')?.noValidate).toBe(true);
    element.querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    fixture.detectChanges();
    expect(component.review()?.invalidRows).toEqual([true, false]);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('examReview.rowError');
    await component.confirmSession();
    expect(create).not.toHaveBeenCalled();
  });

  it.each([1, 200, 201])('reviews %i participants in order and enforces the roster limit', async (count) => {
    const { component, fixture, element, create } = render();
    const users = Array.from({ length: count }, (_, i) => ({ ...first, email: `row${i + 1}@example.test` }));
    component.refTestModel.update((model) => ({ ...model, users }));
    component.onSubmit();
    await fixture.whenStable();

    const review = element.querySelector('app-exam-session-review')!;
    const rows = review.querySelectorAll('ol li');
    expect(rows).toHaveLength(count);
    users.forEach((user, i) => {
      expect(rows[i].textContent?.trim().startsWith(`${i + 1}.`)).toBe(true);
      expect(rows[i].textContent).toContain(user.email);
    });
    expect(component.review()?.validSettings).toBe(true);
    expect(review.querySelectorAll('button')[2].disabled).toBe(count > 200);
    if (count > 200) {
      expect(review.querySelector('[role=alert]')?.textContent).toContain('examReview.limit');
      await component.confirmSession();
    }
    expect(create).not.toHaveBeenCalled();
  });

  it('keeps malformed imports visible and blocks invalid rows, settings and oversized rosters', async () => {
    const { component, create, fixture, element } = render();
    component.onUserImport('incomplete');
    component.onSubmit();
    fixture.detectChanges();
    expect(component.review()?.invalidRows).toEqual([false, false, true]);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('examReview.rowError');
    await component.confirmSession();
    component.editSession();
    component.sessionName.set('  ');
    component.refTestModel.update((m) => ({
      ...m, users: Array.from({ length: 201 }, () => first), numberOfQuestions: 201,
    }));
    component.onSubmit();
    expect(component.review()?.canConfirm).toBe(false);
    expect(component.review()?.validSettings).toBe(false);
    await component.confirmSession();
    expect(create).not.toHaveBeenCalled();
  });

  it('blocks offline writes and clears the review and personal details on access loss', async () => {
    const { fixture, component, create, accessKey, online, element } = render();
    component.onSubmit();
    online.set(false);
    fixture.detectChanges();
    await component.confirmSession();
    expect(create).not.toHaveBeenCalled();
    accessKey.set('');
    fixture.detectChanges();
    expect(component.review()).toBeNull();
    expect(component.refTestModel().users[0].email).toBe('');
    expect(element.textContent).not.toContain(first.email);
    expect(element.textContent).toContain('examReview.revoked');
  });
});

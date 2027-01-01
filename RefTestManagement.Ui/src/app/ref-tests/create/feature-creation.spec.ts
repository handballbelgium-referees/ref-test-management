import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { of, Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  CreateRefTestsGQL,
  GetExamCreationDefaultsGQL,
  GetQuestionsByNumberGQL,
  GetRefTestTitlesGQL,
  SearchQuestionsByNumberGQL,
} from '../../../../graphql/generated';
import { Permissions } from '../../auth/models/permissions';
import { Auth } from '../../auth/services/auth';
import { PermissionsService } from '../../auth/services/permissions';
import { Banner } from '../../services/banner';
import { FeatureAction, FeatureCapabilities } from '../../services/feature-capabilities';
import { RefTestCacheUpdater } from '../services/ref-test-cache-updater';
import { CreateRefTests } from './create-ref-tests';

describe('Creation feature changes', () => {
  const row = { firstName: 'First', lastName: 'Row', email: 'row@example.invalid' };
  const defaults = {
    marker: 'standalone-1', validitySeconds: 86400,
    scoring: {
      passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0,
      negativeScore: false, penalizeGuessingStrategy: true,
    },
    publication: {
      score: 'IMMEDIATE', review: 'MANUAL', revision: 1,
      scoreModes: ['IMMEDIATE', 'MANUAL'], reviewModes: ['IMMEDIATE', 'MANUAL'],
    },
  };

  function render() {
    const status = signal('ready');
    const disabled = signal<FeatureAction[]>([]);
    const denied = signal<string[]>([]);
    const lookup = new Subject<unknown>();
    const fetch = vi.fn(() => lookup);
    const outcome = new Subject<unknown>();
    const mutate = vi.fn(() => outcome);
    const error = vi.fn();
    TestBed.configureTestingModule({
      imports: [CreateRefTests],
      providers: [
        provideRouter([]), provideTranslateService({ fallbackLang: 'en' }),
        { provide: Auth, useValue: { user: signal({ sub: 'staff' }), authenticationState: signal({ status: 'authenticated' }) } },
        { provide: PermissionsService, useValue: {
          hasPermission: (key: string) => !denied().includes(key), refresh: vi.fn(),
        } },
        { provide: FeatureCapabilities, useValue: {
          status,
          has: (key: FeatureAction) => !disabled().includes(key),
        } },
        { provide: GetExamCreationDefaultsGQL, useValue: {
          fetch: () => of({ data: { examCreationDefaults: defaults } }),
        } },
        { provide: CreateRefTestsGQL, useValue: { mutate } },
        { provide: GetQuestionsByNumberGQL, useValue: { fetch } },
        { provide: SearchQuestionsByNumberGQL, useValue: {} },
        { provide: GetRefTestTitlesGQL, useValue: {} },
        { provide: RefTestCacheUpdater, useValue: { invalidateSchedules: vi.fn() } },
        { provide: Banner, useValue: { error } },
      ],
    });
    TestBed.inject(TranslateService).use('en');
    const fixture = TestBed.createComponent(CreateRefTests);
    fixture.detectChanges();
    const component = fixture.componentInstance;
    const model = component['refTestModel'];
    model.update(current => ({ ...current, users: [row], title: { name: 'Training' } }));
    fixture.detectChanges();
    return { fixture, element: fixture.nativeElement as HTMLElement, component, model, disabled, denied, fetch, lookup, outcome, mutate, error, status };
  }

  afterEach(() => TestBed.resetTestingModule());

  it('retains the open library and overrides through loading, then applies verified access loss', () => {
    const { component, fixture, model, disabled, status, denied, mutate } = render();
    component['openTemplates']();
    const scoring = { ...component['scoringDraft']()!, override: { ...defaults.scoring, passingPercentage: 80 } };
    const publication = { ...component['publicationDraft']()!, override: { score: 'MANUAL', review: 'MANUAL' } } as const;
    component['scoringDraft'].set(scoring);
    component['publicationDraft'].set(publication);
    expect(component['canOpenTemplates']()).toBe(true);
    status.set('loading');
    disabled.set(['Templates', 'CreateStandalone', 'CustomScoring', 'CustomPublication']);
    fixture.detectChanges();
    expect(component['templatesOpen']()).toBe(true);
    expect(component['scoringDraft']()).toBe(scoring);
    expect(component['publicationDraft']()).toBe(publication);
    denied.set([Permissions.RefTests.ConfigureScoring, Permissions.RefTests.ConfigurePublication, Permissions.Templates.View]);
    fixture.detectChanges();
    expect(component['templatesOpen']()).toBe(false);
    expect(component['scoringDraft']()?.override).toBeNull();
    expect(component['publicationDraft']()?.override).toBeNull();
    status.set('unavailable');
    denied.set([]);
    fixture.detectChanges();
    expect(component['templatesOpen']()).toBe(false);
    expect(component['scoringDraft']()?.override).toBeNull();
    expect(component['publicationDraft']()?.override).toBeNull();
    expect(model().users).toEqual([row]);
    expect(mutate).not.toHaveBeenCalled();
  });

  it('cancels a question import on confirmed grant loss even while feature checks are pending', () => {
    const { component, fixture, status, lookup, denied, model, fetch } = render();
    component['onQuestionImport']('1.1');
    expect(lookup.observed).toBe(true);
    status.set('loading');
    denied.set([Permissions.Questions.View]);
    fixture.detectChanges();
    expect(lookup.observed).toBe(false);
    status.set('unavailable');
    denied.set([]);
    fixture.detectChanges();
    status.set('ready');
    fixture.detectChanges();
    component['retryQuestionImport']();
    expect(fetch).toHaveBeenCalledOnce();
    expect(model().specificQuestionNumbers).toBe('');
    expect(model().users).toEqual([row]);
  });

  it('offers the picker only with import, view and eligible creation access', () => {
    const { fixture, element, disabled, denied, mutate } = render();
    const trigger = () => element.querySelector('button[data-action="groups"][aria-haspopup="dialog"]');
    disabled.set(['ManageParticipantGroups', 'Templates', 'CreateBatch', 'PasteParticipants']);
    denied.set([Permissions.ParticipantGroups.Edit]);
    fixture.detectChanges();
    expect(trigger()?.textContent).toContain('groupCreation.add');
    expect(trigger()?.querySelector('svg[aria-hidden=true]')).not.toBeNull();
    expect(element.querySelector('app-group-picker')).toBeNull();

    denied.set([Permissions.ParticipantGroups.View]);
    fixture.detectChanges();
    expect(trigger()).toBeNull();
    denied.set([Permissions.RefTests.Approve]);
    for (const action of ['CreateStandalone', 'SubmitForApproval', 'ImportParticipantGroups'] as const) {
      disabled.set([action]);
      fixture.detectChanges();
      expect(trigger()).toBeNull();
    }
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each(['PasteParticipants', 'PasteQuestions'] as const)(
    'closes the paste dialog on %s loss without disabling group selection', action => {
      const { fixture, element, component, disabled, model } = render();
      const trigger = () => element.querySelector<HTMLButtonElement>('button[data-action="groups"]');
      const participants = action === 'PasteParticipants';
      const visible = participants ? component['showImport'] : component['showQuestionImport'];
      if (participants) component['toggleImport']();
      else component['toggleQuestionImport']();
      fixture.detectChanges();
      expect(visible()).toBe(true);
      expect(trigger()?.disabled).toBe(true);
      disabled.set([action]);
      fixture.detectChanges();
      expect(visible()).toBe(false);
      expect(trigger()?.disabled).toBe(false);
      disabled.set([]);
      fixture.detectChanges();
      expect(visible()).toBe(false);
      expect(model().users).toEqual([row]);
    },
  );

  it('only offers the lazy library in an eligible creator and closes it on revocation', () => {
    const { fixture, element, component, disabled, denied, fetch, mutate } = render();
    const trigger = () => element.querySelector<HTMLButtonElement>('button[aria-haspopup="dialog"]:not([data-action])');
    expect(trigger()?.textContent).toContain('templates.title');
    expect(trigger()?.querySelector('svg[aria-hidden=true]')).not.toBeNull();
    expect(element.querySelector('app-template-library')).toBeNull();
    expect(fetch).not.toHaveBeenCalled();
    denied.set([Permissions.Templates.View]);
    fixture.detectChanges();
    expect(trigger()).toBeNull();
    denied.set([Permissions.Templates.Edit]);
    fixture.detectChanges();
    trigger()!.click();
    expect(component['templatesOpen']()).toBe(true);
    disabled.set(['Templates']);
    fixture.detectChanges();
    expect(component['templatesOpen']()).toBe(false);
    expect(trigger()).toBeNull();
    expect(component['refTestModel']().users).toEqual([row]);
    expect(mutate).not.toHaveBeenCalled();
  });

  it('keeps the selected numbers in order and refuses to save hidden choices', () => {
    const { component, disabled, denied } = render();
    for (const number of ['03:B', '02.A']) component['onQuestionSelect']({ number, phrase: {} });
    expect(component['templateConfiguration']()).toMatchObject({
      numberOfQuestions: 2, selection: 'FIXED', specificQuestionNumbers: ['03:B', '02.A'],
    });
    disabled.set(['SearchQuestions', 'PasteQuestions']);
    expect(component['templateConfiguration']()).not.toBeNull();
    denied.set([Permissions.Questions.View]);
    expect(component['templateConfiguration']()).toBeNull();
    expect(component['selectedQuestions']()).toHaveLength(2);
  });

  it('preserves unconfirmed title text across suggestion changes without keeping the former selection', () => {
    const { fixture, element, model, disabled } = render();
    const search = () => element.querySelector<HTMLInputElement>('app-title-autocomplete input')!;
    search().value = 'New title';
    search().dispatchEvent(new Event('input', { bubbles: true }));
    disabled.set(['SuggestTitles']);
    fixture.detectChanges();
    expect(element.querySelector<HTMLInputElement>('#session-title')?.value).toBe('New title');
    disabled.set([]);
    fixture.detectChanges();
    expect(search().value).toBe('New title');
    expect(model().title).toBeNull();
  });

  it('requires approval submission for non-approvers and keeps entered rows through a feature outage', () => {
    const { component, fixture, element, model, disabled, denied, mutate } = render();
    disabled.set(['SubmitForApproval']);
    expect(component['blocked']()).toBe(false);
    denied.set([Permissions.RefTests.Approve]);
    fixture.detectChanges();
    expect(element.textContent).toContain('featureCreation.unavailable');
    component['onSubmit']();
    expect(component['standaloneReview']()).toBeNull();
    disabled.set([]);
    component['onSubmit']();
    expect(component['standaloneReview']()).not.toBeNull();
    disabled.set(['CreateStandalone']);
    fixture.detectChanges();
    component['confirmStandalone']();
    expect(model().users).toEqual([row]);
    disabled.set([]);
    fixture.detectChanges();
    expect(mutate).not.toHaveBeenCalled();
  });

  it('keeps multiple participants until explicit removal and permits a single inherited exam', () => {
    const { component, fixture, element, disabled, model } = render();
    component['addUser']();
    disabled.set(['CreateBatch', 'PasteParticipants', 'CustomWindows', 'CustomScoring', 'CustomPublication',
      'NewAutoResults', 'NewAutoInvitations', 'ChooseQuestions', 'IndividualDraw', 'SuggestTitles']);
    fixture.detectChanges();
    expect(element.textContent).toContain('featureCreation.single');
    expect(element.textContent).toContain('featureCreation.inherited');
    expect(element.querySelector('app-title-autocomplete, app-question-search-autocomplete, [name=opening]')).toBeNull();
    expect(element.querySelector<HTMLInputElement>('#session-title')?.value).toBe('Training');
    component['addUser']();
    component['onUserImport']('row@example.invalid');
    expect(model().users).toHaveLength(2);
    expect(component['blocked']()).toBe(true);
    component['removeUser'](1);
    component['onSubmit']();
    expect(component['standaloneReview']()?.input.schedule).toMatchObject({ mode: 'DISABLED', validity: 'PT86400S' });
  });

  it('requires an explicit return to defaults after withdrawn overrides, draws and notifications', () => {
    const { component, fixture, element, disabled, model } = render();
    const publication = component['publicationDraft'];
    const scoring = component['scoringDraft'];
    component['changePublication']({ ...publication()!, override: { score: 'MANUAL', review: 'MANUAL' } });
    component['changeScoring']({ ...scoring()!, override: {
      passingPercentage: 80, inCorrect: -1, notAnswered: 0, negativeScore: false, penalizeGuessingStrategy: true,
    } });
    component['schedule'].update(value => ({ ...value, days: 2, mode: 'AS_SOON_AS_ELIGIBLE' }));
    model.update(value => ({ ...value, sendResults: true, randomQuestionsForEachUser: true }));
    disabled.set(['CustomScoring', 'CustomPublication', 'CustomWindows', 'IndividualDraw', 'NewAutoResults', 'NewAutoInvitations']);
    fixture.detectChanges();
    expect(scoring()?.override?.passingPercentage).toBe(80);
    expect(publication()?.override?.score).toBe('MANUAL');
    expect(component['schedule']().days).toBe(2);
    expect(model().sendResults).toBe(true);
    component['onSubmit']();
    expect(component['standaloneReview']()).toBeNull();
    element.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
    expect(scoring()?.override).toBeNull();
    expect(publication()?.override).toBeNull();
    expect(component['schedule']()).toMatchObject({ days: 1, mode: 'DISABLED' });
    expect(model()).toMatchObject({ users: [row], sendResults: false, randomQuestionsForEachUser: false });
    expect(component['blocked']()).toBe(false);
  });

  it('checks lookup and search grants separately, cancelling a pending exact lookup when disabled', () => {
    const { component, fixture, fetch, lookup, disabled, denied, model } = render();
    denied.set([Permissions.Questions.View, Permissions.RefTests.ViewTitles]);
    component['onQuestionImport']('1.1');
    expect(fetch).not.toHaveBeenCalled();
    expect(component['canSearchTitles']()).toBe(false);
    expect(component['canSearchQuestions']()).toBe(true);
    denied.set([Permissions.Questions.Search]);
    expect(component['canSearchQuestions']()).toBe(false);
    component['onQuestionImport']('1.1');
    expect(fetch).toHaveBeenCalledOnce();
    disabled.set(['LookupQuestions']);
    fixture.detectChanges();
    expect(lookup.observed).toBe(false);
    lookup.next({ data: { questionsByNumber: [{ number: '1.1', phrase: { en: 'Question' } }] } });
    expect(model().specificQuestionNumbers).toBe('');
    denied.set([]);
    component['onQuestionSelect']({ number: '2.2', phrase: { en: 'Question' } });
    disabled.set(['ChooseQuestions']);
    expect(model().specificQuestionNumbers).toBe('2.2');
    expect(component['blocked']()).toBe(true);
    component['restoreAvailableDefaults']();
    expect(model().specificQuestionNumbers).toBe('');
    expect(component['blocked']()).toBe(false);
  });

  it('returns to the same draft after a typed refusal and never retries automatically', () => {
    const { component, model, outcome, mutate, error } = render();
    component['onSubmit']();
    component['confirmStandalone']();
    outcome.error(new CombinedGraphQLErrors({ errors: [{ message: 'Rejected', extensions: { code: 'FEATURE_DISABLED' } }] }));
    expect(error).toHaveBeenCalledWith('featureCreation.incompatible');
    expect(component['standaloneReview']()).toBeNull();
    expect(component['submissionError']()).toBe('');
    expect(model().users).toEqual([row]);
    expect(mutate).toHaveBeenCalledOnce();
  });
});

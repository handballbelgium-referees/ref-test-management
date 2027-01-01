import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, provideRouter, Router } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { NEVER, of, Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  CreateRefTestsGQL, GetExamCreationDefaultsGQL, GetQuestionsByNumberGQL,
  GetRefTestTitlesGQL, SearchQuestionsByNumberGQL,
} from '../../../../../graphql/generated';
import { Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { ExamSessionData } from '../../../exam-sessions/exam-session-data';
import { Banner } from '../../../services/banner';
import { FeatureAction, FeatureCapabilities } from '../../../services/feature-capabilities';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';
import { CreateRefTests } from '../create-ref-tests';
import type { TemplatePreview } from './template-data';

function preview(session = false): TemplatePreview {
  return {
    id: 'template', version: '4', name: 'Spring', selection: 'FIXED',
    numberOfQuestions: 2, specificQuestionNumbers: ['01-B', '02.A'], maxTimeInMinutes: 45,
    invitationMode: 'DISABLED', sendAutomatedResults: false, inheritPublication: true, publicationOverride: null,
    inheritScoring: false, scoringOverride: {
      passingPercentage: 80, inCorrect: -1, notAnswered: 0, negativeScore: false, penalizeGuessingStrategy: true,
    },
    problems: [],
    defaults: {
      marker: 'fresh', validitySeconds: 86400,
      scoring: {
        passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0, negativeScore: false,
        penalizeGuessingStrategy: true,
      },
      publication: {
        score: 'IMMEDIATE', review: session ? 'SESSION_CLOSE' : 'MANUAL', revision: 1,
        scoreModes: ['IMMEDIATE', 'MANUAL'], reviewModes: session ? ['MANUAL', 'SESSION_CLOSE'] : ['IMMEDIATE', 'MANUAL'],
      },
    },
  };
}

const row = { firstName: 'First', lastName: 'Fixture', email: 'row@example.invalid' };

async function setup(session = false) {
  const subject = signal('staff');
  let retire!: () => void;
  const staff = {
    locked: signal(false),
    onSuspend: () => () => {},
    onReady: () => () => {},
    onRetire: (callback: () => void) => { retire = callback; return () => {}; },
  };
  const disabled = signal<FeatureAction[]>([]);
  const denied = signal<string[]>([]);
  const lookup = new Subject<unknown>();
  const titles = new Subject<unknown>();
  const fetch = vi.fn(() => lookup);
  const mutate = vi.fn(() => NEVER);
  const create = vi.fn().mockResolvedValue({ sessionId: 'session' });
  const source = preview(session);
  TestBed.configureTestingModule({
    imports: [CreateRefTests],
    providers: [
      provideRouter([]), provideTranslateService({ fallbackLang: 'en' }),
      { provide: ActivatedRoute, useValue: { snapshot: { data: { examSession: session } } } },
      { provide: Auth, useValue: { user: () => ({ sub: subject() }), authenticationState: () => ({ status: 'authenticated' }), session: staff } },
      { provide: PermissionsService, useValue: { hasPermission: (key: string) => !denied().includes(key), refresh: vi.fn() } },
      { provide: FeatureCapabilities, useValue: { has: (key: FeatureAction) => !disabled().includes(key) } },
      { provide: GetExamCreationDefaultsGQL, useValue: { fetch: () => of({ data: { examCreationDefaults: source.defaults } }) } },
      { provide: CreateRefTestsGQL, useValue: { mutate } },
      { provide: ExamSessionData, useValue: { create, accessKey: subject, creationAccessKey: subject, online: () => true, staff } },
      { provide: GetQuestionsByNumberGQL, useValue: { fetch } },
      { provide: SearchQuestionsByNumberGQL, useValue: {} },
      { provide: GetRefTestTitlesGQL, useValue: { watch: () => ({ valueChanges: titles }) } },
      { provide: RefTestCacheUpdater, useValue: {} },
      { provide: Banner, useValue: { error: vi.fn() } },
    ],
  });
  await TestBed.compileComponents();
  vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(CreateRefTests);
  fixture.detectChanges();
  const component = fixture.componentInstance;
  const model = component['refTestModel'];
  const prepare = () => {
    component['sessionName'].set('Previous sitting');
    model.update(value => ({ ...value, title: { id: 'previous', name: 'Previous' }, users: [row] }));
    component['pendingTitle'].set('Uncommitted');
    component['schedule'].update(value => ({ ...value, immediate: false, opening: '2099-01-01T10:00' }));
  };
  prepare();
  const apply = (resets: string[] = []) => {
    component['openTemplates']();
    component['applyTemplate']({ source, revision: component['draftRevision'](), resets });
  };
  return { component, fixture, model, apply, source, create, mutate, lookup, titles, fetch, disabled, subject, denied, retire };
}

describe('Detached template drafts', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('clears a detached template and pending lookup on same-subject retirement', async () => {
    const { component, model, apply, lookup, retire, mutate } = await setup();
    apply();
    expect(model().specificQuestionNumbers).toBeTruthy();
    component['checkNumbers']();
    expect(lookup.observed).toBe(true);
    retire();
    expect(lookup.observed).toBe(false);
    expect(model().specificQuestionNumbers).toBe('');
    expect(component['selectedQuestions']()).toEqual([]);
    expect(component['scoringDraft']()).toBeNull();
    expect(component['publicationDraft']()).toBeNull();
    component['confirmStandalone']();
    expect(mutate).not.toHaveBeenCalled();
  });

  it.each([true, false])('confirms only the final edited copy after template access is removed (session %s)', async session => {
    const { component, model, apply, source, disabled, fixture, create, mutate } = await setup(session);
    apply();
    fixture.detectChanges();
    expect(component['templatesOpen']()).toBe(false);
    expect(component['sessionName']()).toBe('');
    expect(component['pendingTitle']()).toBe('');
    expect(model().users).toMatchObject([{ firstName: '', lastName: '', email: '' }]);
    expect(model().title).toBeNull();
    expect(model().specificQuestionNumbers).toBe('01-B, 02.A');
    expect(component['schedule']().immediate).toBe(true);
    expect(create).not.toHaveBeenCalled();
    expect(mutate).not.toHaveBeenCalled();
    disabled.set(['Templates']);
    source.specificQuestionNumbers!.reverse();
    component['sessionName'].set('Final sitting');
    model.update(value => ({ ...value, title: { name: 'Final' }, users: [row], maxTimeInMinutes: 37 }));
    fixture.detectChanges();
    component['onSubmit']();
    const reviewed = session ? component['review']()?.input : component['standaloneReview']()?.input;
    expect(reviewed).toMatchObject({
      title: { name: 'Final' }, numberOfQuestions: 2, maxTimeInMinutes: 37,
      specificQuestionNumbers: ['01-B', '02.A'], scoringOverride: { passingPercentage: 80 },
      expectedCreationMarker: 'fresh', sendAutomatedResults: false, sendAutomatedInvitations: false,
    });
    expect(JSON.stringify(reviewed)).not.toMatch(/template|previous/i);
    if (session) {
      await component['confirmSession']();
      expect(create).toHaveBeenCalledExactlyOnceWith(reviewed);
    } else {
      component['confirmStandalone']();
      component['confirmStandalone']();
      expect(mutate).toHaveBeenCalledExactlyOnceWith({ fetchPolicy: 'no-cache', variables: { input: reviewed } });
    }
  });

  it('detects same-viewer changes, pending buffers and a completed import while previewing', async () => {
    const { component, source, model, lookup } = await setup();
    component['onQuestionImport']('03');
    component['openTemplates']();
    for (const change of [
      () => component['bufferChanged'](),
      () => component['sessionName'].set('Changed'),
      () => model.update(value => ({ ...value, maxTimeInMinutes: 90 })),
      () => component['schedule'].update(value => ({ ...value, immediate: true })),
      () => lookup.next({ data: { questionsByNumber: [{ number: '03', phrase: {} }] } }),
    ]) {
      const revision = component['draftRevision']();
      change();
      component['applyTemplate']({ source, revision, resets: [] });
      expect(model().users).toEqual([row]);
      expect(component['templatesOpen']()).toBe(true);
    }
    expect(model().specificQuestionNumbers).toBe('03');
    component['closeTemplates']();
    expect(model().maxTimeInMinutes).toBe(90);
  });

  it('destroys the former autocomplete before a late title result can refill the draft', async () => {
    const { fixture, titles, apply, model } = await setup();
    const title = () => fixture.nativeElement.querySelector('#title-autocomplete-input') as HTMLInputElement;
    const old = title();
    old.value = 'Draft';
    old.dispatchEvent(new Event('input', { bubbles: true }));
    old.dispatchEvent(new Event('blur'));
    await vi.waitFor(() => expect(titles.observed).toBe(true));
    apply();
    fixture.detectChanges();
    expect(titles.observed).toBe(false);
    titles.next({ data: { refTestTitles: { edges: [{ node: { id: 'old', value: 'Draft' } }] } } });
    await fixture.whenStable();
    expect(title()).not.toBe(old);
    expect(title().value).toBe('');
    expect(model().title).toBeNull();
  });

  it('cancels the previous lookup, requires fresh timed dates and clears all values on identity change', async () => {
    const { component, model, source, subject, fixture, lookup, apply } = await setup();
    component['onQuestionImport']('03');
    source.invitationMode = 'SCHEDULED';
    apply();
    expect(lookup.observed).toBe(false);
    lookup.next({ data: { questionsByNumber: [{ number: '03', phrase: {} }] } });
    expect(model().specificQuestionNumbers).toBe('01-B, 02.A');
    expect(component['validSchedule']()).toBe(false);
    expect(component['schedule']().mode).toBe('SCHEDULED');
    subject.set('colleague');
    fixture.detectChanges();
    expect(model().specificQuestionNumbers).toBe('');
    expect(component['fixedDraft']()).toBe(false);
    expect(component['scoringDraft']()?.override).toBeNull();
  });

  it('preserves an incompatible setup until staff choose an explicit reset and blocks a later permission loss', async () => {
    const { component, source, model, apply, disabled, denied, fixture } = await setup();
    source.inheritPublication = false;
    source.publicationOverride = { score: 'IMMEDIATE', review: 'SESSION_CLOSE' };
    disabled.set(['NewAutoResults']);
    source.sendAutomatedResults = true;
    apply(['publication']);
    expect(model().users).toEqual([row]);
    apply(['publication', 'results']);
    expect(component['publicationDraft']()?.override).toBeNull();
    expect(model().sendResults).toBe(false);
    denied.set([Permissions.RefTests.ConfigureScoring]);
    fixture.detectChanges();
    expect(component['blocked']()).toBe(true);
    component['restoreAvailableDefaults']();
    expect(component['blocked']()).toBe(false);
    expect(model().specificQuestionNumbers).toBe('01-B, 02.A');
  });

  it('keeps the original order while replacing one missing number independent of search and paste', async () => {
    const { component, source, model, apply, fetch, lookup, disabled } = await setup();
    disabled.set(['PasteQuestions', 'SearchQuestions']);
    source.problems = [{ field: 'questions', code: 'REFTEST_QUESTIONS_MISSING', position: 0 }];
    apply();
    expect(component['blocked']()).toBe(true);
    expect(component['templateConfiguration']()).toBeNull();
    component['editingNumber'].set('01-B');
    component['checkNumbers']('02.A');
    expect(fetch).not.toHaveBeenCalled();
    component['checkNumbers']('03');
    expect(fetch).toHaveBeenCalledWith(expect.objectContaining({ variables: { numbers: ['03', '02.A'] } }));
    lookup.next({ data: { questionsByNumber: [{ number: '02.A', phrase: {} }, { number: '03', phrase: {} }] } });
    expect(model().specificQuestionNumbers).toBe('03, 02.A');
    expect(component['blocked']()).toBe(false);
    component['onQuestionRemove']('03');
    expect(model().numberOfQuestions).toBe(1);
    component['onQuestionRemove']('02.A');
    expect(component['blocked']()).toBe(true);
    component['chooseRandom']();
    expect(component['templateConfiguration']()?.selection).toBe('SHARED_RANDOM');
  });

  it('hides restricted numbers on a session review without discarding its approved size or roster', async () => {
    const { component, apply, model, fixture, denied } = await setup(true);
    apply();
    component['sessionName'].set('Sitting');
    model.update(value => ({ ...value, users: [row], title: { name: 'Final' } }));
    fixture.detectChanges();
    component['onSubmit']();
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('01-B, 02.A');
    denied.set([Permissions.Questions.View]);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).not.toContain('01-B');
    expect(component['review']()?.input.specificQuestionNumbers).toEqual(['01-B', '02.A']);
    component['editSession']();
    component['restoreAvailableDefaults']();
    expect(model()).toMatchObject({
      numberOfQuestions: 2, maxTimeInMinutes: 45, users: [row], randomQuestionsForEachUser: false,
      specificQuestionNumbers: '',
    });
  });

  it('retains the unresolved list on upstream failure and rejects late responses after lookup revocation', async () => {
    const { component, model, apply, lookup, disabled, fixture } = await setup();
    apply();
    component['checkNumbers']();
    lookup.next({ error: new Error('unavailable') });
    expect(component['lookupError']()).toBe('fixedQuestions.unavailable');
    component['checkNumbers']();
    disabled.set(['LookupQuestions']);
    fixture.detectChanges();
    expect(lookup.observed).toBe(false);
    expect(component['blocked']()).toBe(true);
    expect(model().specificQuestionNumbers).toBe('01-B, 02.A');
    expect(fixture.nativeElement.querySelector('app-question-search-autocomplete')).toBeNull();
  });
});

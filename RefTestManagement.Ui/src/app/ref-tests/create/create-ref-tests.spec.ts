import { ComponentFixture, TestBed } from '@angular/core/testing';
import { signal, WritableSignal } from '@angular/core';
import { By } from '@angular/platform-browser';
import { ActivatedRoute, provideRouter, Router } from '@angular/router';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { CreateRefTestsGQL, GetQuestionsByNumberGQL, GetRefTestTitlesGQL } from '../../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../../auth/models/permissions';
import { PermissionsService } from '../../auth/services/permissions';
import { ExamSessionData } from '../../exam-sessions/exam-session-data';
import { RefTestCacheUpdater } from '../services/ref-test-cache-updater';
import { SessionReview } from '../../exam-sessions/exam-session-review';
import { Banner } from '../../services/banner';
import { ScheduleDraft } from '../../shared/components/exam-schedule/schedule-time';
import { CreateRefTests } from './create-ref-tests';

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
  loading: () => boolean;
  loadingQuestions: () => boolean;
  questionImportError: () => boolean;
  showQuestionImport: WritableSignal<boolean>;
  onSubmit(): void;
  onQuestionImport(text: string): void;
  retryQuestionImport(): void;
}

describe('CreateRefTests', () => {
  const canCreate = signal(true);
  const invalidateSchedules = vi.fn();
  const shared = { firstName: 'First', lastName: 'Row', email: 'shared@example.invalid' };
  const failed = { ...shared, firstName: 'Second' };
  let mutation = new Subject<unknown>();
  const questionImportResults: Subject<IQuestionImportResult>[] = [];
  const mutate = vi.fn(() => mutation.asObservable());
  const fetchQuestions = vi.fn(() => {
    const result = new Subject<IQuestionImportResult>();
    questionImportResults.push(result);
    return result.asObservable();
  });
  const banner = { error: vi.fn(), success: vi.fn() };

  beforeEach(() => {
    canCreate.set(true);
    invalidateSchedules.mockClear();
    mutation = new Subject<unknown>();
    questionImportResults.length = 0;
    mutate.mockClear();
    fetchQuestions.mockClear();
    banner.error.mockClear();
    banner.success.mockClear();

    TestBed.configureTestingModule({
      imports: [CreateRefTests],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: PermissionsService, useValue: { hasPermission: () => canCreate(), refresh: vi.fn() } },
        { provide: RefTestCacheUpdater, useValue: { invalidateSchedules } },
        { provide: CreateRefTestsGQL, useValue: { mutate } },
        { provide: GetQuestionsByNumberGQL, useValue: { fetch: fetchQuestions } },
        { provide: Banner, useValue: banner },
      ],
    }).overrideComponent(CreateRefTests, { set: { imports: [], template: '' } });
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

  it('keeps mutation loading active and ignores duplicate submits until the request completes', () => {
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

    expect(mutate).toHaveBeenCalledOnce();
    expect(component.loading()).toBe(true);

    mutation.error(new Error('creation failed'));
    expect(component.loading()).toBe(false);
    expect(banner.error).toHaveBeenCalledWith('creation failed');
  });

  it('keeps the window without mail, refuses a repeated time without its offset and retains the draft on rejection', () => {
    vi.setSystemTime(new Date('2027-01-01T00:00:00Z'));
    const { component } = render();
    component.refTestModel.update(model => ({
      ...model, title: { name: 'Training' },
      users: [{ firstName: 'First', lastName: 'Row', email: 'row@example.invalid' }],
    }));
    component.schedule.update(draft => ({
      ...draft, timeZoneId: 'Europe/Brussels', immediate: false, opensAt: '2027-10-31T02:30',
    }));
    component.onSubmit();
    expect(mutate).not.toHaveBeenCalled();
    component.schedule.update(draft => ({ ...draft, opensAtOffset: '+01:00' }));
    component.onSubmit();
    expect(mutate).toHaveBeenCalledWith({ variables: { input: expect.objectContaining({
      sendAutomatedInvitations: false,
      schedule: { mode: 'DISABLED', opensAt: '2027-10-31T02:30:00+01:00',
        validity: 'PT604800S', timeZoneId: 'Europe/Brussels' },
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
    component.schedule.update(draft => ({ ...draft, days: 5, mode: 'AS_SOON_AS_ELIGIBLE' }));
    component.onSubmit();
    const partialSuccess = () => {
      mutation.next({ data: { createRefTests: { createRefTestsResult: {
        totalRequested: 2, successfullyCreated: 1, failed: 1, errors: [{ user: failed, errorMessage: 'Failed' }],
      } } } });
      mutation.complete();
    };
    return { component, fixture, partialSuccess };
  }

  it('keeps only unsuccessful rows and preserves their questions, duration and schedule', () => {
    const { component, partialSuccess } = submitBatch();
    partialSuccess();
    expect(invalidateSchedules).toHaveBeenCalledTimes(1);
    expect(component.refTestModel()).toMatchObject({
      users: [failed], numberOfQuestions: 2, specificQuestionNumbers: '2.1, 1.4', maxTimeInMinutes: 45,
    });
    expect(component.schedule()).toMatchObject({ days: 5, mode: 'AS_SOON_AS_ELIGIBLE' });
    component.onSubmit();
    expect(mutate).toHaveBeenLastCalledWith({ variables: { input: expect.objectContaining({
      users: [expect.objectContaining({ firstName: 'Second', lastName: 'Row', email: 'shared@example.invalid' })],
      specificQuestionNumbers: ['2.1', '1.4'], maxTimeInMinutes: 45,
      schedule: expect.objectContaining({ mode: 'AS_SOON_AS_ELIGIBLE', validity: 'PT432000S' }),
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
    expect(fetchQuestions).toHaveBeenLastCalledWith({ variables: { numbers: ['1.1', '2.2'] } });
    questionImportResults[1].next({
      data: { questionsByNumber: [{ number: '1.1', phrase: { en: 'Question' } }] },
    });

    expect(component.questionImportError()).toBe(false);
    expect(component.showQuestionImport()).toBe(false);
  });
});

describe('CreateRefTests in exam session mode', () => {
  const first = { firstName: 'First', lastName: 'One', email: 'row1@example.test' };
  const second = { firstName: 'Second', lastName: 'Two', email: 'row2@example.test' };

  function render(withTitles = false) {
    const create = vi.fn().mockResolvedValue({ sessionId: 'session' });
    const accessKey = signal('staff');
    const online = signal(true);
    const mutate = vi.fn();
    TestBed.configureTestingModule({
      imports: [CreateRefTests],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: ActivatedRoute, useValue: { snapshot: { data: { examSession: true } } } },
        { provide: ExamSessionData, useValue: { create, accessKey, online } },
        { provide: PermissionsService, useValue: {
          hasPermission: (key: string) => ExamSessionAccess.create.some((p) => p === key) ||
            (withTitles && key === Permissions.RefTests.ViewTitles),
        } },
        { provide: CreateRefTestsGQL, useValue: { mutate } },
        { provide: GetQuestionsByNumberGQL, useValue: {} },
        { provide: GetRefTestTitlesGQL, useValue: {} },
        { provide: Banner, useValue: {} },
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
    return { fixture, element, component, create, navigate, mutate, accessKey, online };
  }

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

  it('ignores repeated confirmation and reconciles a lost response using the identical submission', async () => {
    const { component, create, navigate, mutate, fixture, element } = render();
    create.mockRejectedValueOnce(new Error('EXAM_SESSION_RETRYABLE'));
    component.refTestModel.update((model) => ({
      ...model, title: { name: 'Training', id: 'existing' }, randomQuestionsForEachUser: true,
    }));
    component.onSubmit();
    const input = component.review()!.input;
    expect(input.selection).toBe('RANDOM_PER_PARTICIPANT');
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
    expect(navigate).toHaveBeenCalledWith(['/exam-sessions', 'session']);
    expect(mutate).not.toHaveBeenCalled();
  });

  it('preserves fixed question order and keeps invitation, opening and exclusive deadline separate', () => {
    const { component } = render();
    component.refTestModel.update((model) => ({
      ...model, specificQuestionNumbers: '2.1, 1.4', numberOfQuestions: 2,
      sendResults: true,
    }));
    component.schedule.update(draft => ({
      ...draft, mode: 'SCHEDULED', timeZoneId: 'Europe/Brussels', immediate: false, fixed: true,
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
      ...draft, timeZoneId: 'UTC', immediate: false, opensAt: '2030-01-03T11:25',
    }));
    component.onSubmit();
    await component.confirmSession();
    fixture.detectChanges();
    expect(create.mock.calls[0][0]).toMatchObject({
      sendAutomatedInvitations: false,
      schedule: { mode: 'DISABLED', opensAt: '2030-01-03T11:25:00+00:00' },
    });
    expect(element.textContent).toContain('examSchedule.invalid');
    component.editSession();
    expect(component.schedule().opensAt).toBe('2030-01-03T11:25');
  });

  it('requires a new review if the chosen opening elapses before confirmation', async () => {
    try {
      vi.setSystemTime(new Date('2030-01-03T11:24:59Z'));
      const { component, create, fixture, element } = render();
      component.schedule.update(draft => ({
        ...draft, timeZoneId: 'UTC', immediate: false, opensAt: '2030-01-03T11:25',
      }));
      component.onSubmit();
      expect(component.review()?.canConfirm).toBe(true);
      vi.setSystemTime(new Date('2030-01-03T11:25:01Z'));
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

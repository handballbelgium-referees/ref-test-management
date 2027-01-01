import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, provideRouter, Router } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { NEVER, of, Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  AddParticipantGroupMemberGQL, CorrectParticipantGroupMemberGQL, CreateParticipantGroupGQL,
  CreateRefTestsGQL, CreateRefTestsFromGroupsGQL, GetExamCreationDefaultsGQL,
  GetParticipantGroupMembersGQL, GetParticipantGroupsGQL, GetQuestionsByNumberGQL,
  GetRefTestTitlesGQL, RemoveParticipantGroupMemberGQL, RenameParticipantGroupGQL,
  RenewParticipantGroupMemberGQL, RetireParticipantGroupGQL, SearchQuestionsByNumberGQL,
} from '../../../../../graphql/generated';
import { Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { ExamSessionData, RosterRefusal } from '../../../exam-sessions/exam-session-data';
import { Banner } from '../../../services/banner';
import { FeatureAction, FeatureCapabilities } from '../../../services/feature-capabilities';
import { RefTestCacheUpdater } from '../../services/ref-test-cache-updater';
import { CreateRefTests, IUserData } from '../create-ref-tests';
import type { TemplatePreview } from '../templates/template-data';

const person = (id: number) => ({
  firstName: 'Row ' + id, lastName: 'Fixture', email: 'row-' + id + '@example.invalid',
});
const group = { id: crypto.randomUUID(), name: 'Spring group', count: 2, version: '9007199254740993' };
const contacts = [1, 2].map(n => ({
  id: crypto.randomUUID(), version: String(n), ...person(n),
  confirmedAtUtc: '2098-01-01T00:00:00Z', expiresAtUtc: '2099-01-01T00:00:00Z',
}));

async function setup(session: boolean, existing: IUserData[] = [person(0)]) {
  const subject = signal('staff');
  const disabled = signal<FeatureAction[]>(['ManageParticipantGroups', 'SuggestTitles']);
  const denied = signal<string[]>([]);
  const status = signal('ready');
  const permissions = signal([Permissions.ParticipantGroups.View, Permissions.RefTests.Create]);
  const response = new Subject<unknown>();
  const grouped = vi.fn(() => response);
  const manual = vi.fn(() => NEVER);
  const create = vi.fn().mockResolvedValue({ sessionId: 'session' });
  const list = vi.fn(() => of({ data: { participantGroups: { items: [group], hasMore: false } } }));
  const members = vi.fn(() => of({ data: { participantGroupMembers: { items: contacts, hasMore: false } } }));
  const defaults: TemplatePreview['defaults'] = {
    marker: 'fresh', validitySeconds: 86400,
    scoring: { passingPercentage: 70, correct: 1, inCorrect: -1, notAnswered: 0,
      negativeScore: false, penalizeGuessingStrategy: true },
    publication: {
      score: 'IMMEDIATE', review: session ? 'SESSION_CLOSE' : 'MANUAL', revision: 1,
      scoreModes: ['IMMEDIATE', 'MANUAL'], reviewModes: session ? ['MANUAL', 'SESSION_CLOSE'] : ['IMMEDIATE', 'MANUAL'],
    },
  };
  const error = vi.fn();
  const invalidateSchedules = vi.fn();
  TestBed.configureTestingModule({
    imports: [CreateRefTests],
    providers: [
      provideRouter([]), provideTranslateService({ fallbackLang: 'en' }),
      { provide: ActivatedRoute, useValue: { snapshot: { data: { examSession: session } } } },
      { provide: Auth, useValue: { user: () => ({ sub: subject() }), authenticationState: () => ({ status: 'authenticated' }) } },
      { provide: PermissionsService, useValue: {
        permissions, hasPermission: (key: string) => !denied().includes(key), refresh: vi.fn(),
      } },
      { provide: FeatureCapabilities, useValue: { status, has: (key: FeatureAction) => !disabled().includes(key), refresh: vi.fn() } },
      { provide: GetExamCreationDefaultsGQL, useValue: { fetch: () => of({ data: { examCreationDefaults: defaults } }) } },
      { provide: CreateRefTestsGQL, useValue: { mutate: manual } },
      { provide: CreateRefTestsFromGroupsGQL, useValue: { mutate: grouped } },
      { provide: ExamSessionData, useValue: { create, accessKey: subject, creationAccessKey: subject, online: () => true } },
      { provide: GetQuestionsByNumberGQL, useValue: {} },
      { provide: SearchQuestionsByNumberGQL, useValue: {} },
      { provide: GetRefTestTitlesGQL, useValue: { watch: () => ({ valueChanges: NEVER }) } },
      { provide: RefTestCacheUpdater, useValue: { invalidateSchedules } },
      { provide: Banner, useValue: { error, success: vi.fn(), warning: vi.fn() } },
      { provide: GetParticipantGroupsGQL, useValue: { fetch: list } },
      { provide: GetParticipantGroupMembersGQL, useValue: { fetch: members } },
      ...[CreateParticipantGroupGQL, RenameParticipantGroupGQL, RetireParticipantGroupGQL,
        AddParticipantGroupMemberGQL, CorrectParticipantGroupMemberGQL, RenewParticipantGroupMemberGQL,
        RemoveParticipantGroupMemberGQL].map(provide => ({ provide, useValue: {} })),
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(CreateRefTests);
  const root = fixture.nativeElement as HTMLElement;
  const component = fixture.componentInstance;
  const model = component['refTestModel'];
  const flush = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await flush();
  const populate = () => {
    component['sessionName'].set('Sitting');
    model.update(value => ({ ...value, users: existing.length ? existing : value.users,
      title: { name: 'Exam' }, maxTimeInMinutes: 45, numberOfQuestions: 5 }));
    fixture.detectChanges();
  };
  populate();

  const control = (action: string, index = 0) =>
    root.querySelectorAll<HTMLButtonElement>('[data-action="' + action + '"]')[index];
  const click = async (action: string, index = 0) => {
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(control(action, index)?.disabled, action).toBe(false);
    });
    control(action, index).click();
    await flush();
  };
  const propose = async (whole = true) => {
    await click('groups');
    await click('open');
    await click(whole ? 'whole' : 'pick');
    await click('review');
    await vi.waitFor(() => { fixture.detectChanges(); expect(control('apply')).toBeDefined(); });
  };
  const apply = async (whole = true) => {
    await propose(whole);
    await click('apply');
    await vi.waitFor(() => { fixture.detectChanges(); expect(root.querySelector('app-group-picker')).toBeNull(); });
  };
  const keep = async () => {
    const checkbox = root.querySelector<HTMLInputElement>('app-roster-preview input[type="checkbox"]:not(:checked)');
    expect(checkbox).not.toBeNull();
    checkbox!.click();
    await flush();
  };
  const replace = () => {
    const source: TemplatePreview = {
      id: 'template', version: '2', name: 'Summer', selection: 'SHARED_RANDOM',
      numberOfQuestions: 8, maxTimeInMinutes: 30, specificQuestionNumbers: [],
      invitationMode: 'DISABLED', sendAutomatedResults: false, inheritPublication: true, publicationOverride: null,
      inheritScoring: true, scoringOverride: null, defaults, problems: [],
    };
    component['openTemplates']();
    component['applyTemplate']({ source, revision: component['draftRevision'](), resets: [] });
    fixture.detectChanges();
  };
  const outcome = (indices: number[], total = 3, failed = 1) => {
    response.next({ data: { createRefTests: { createRefTestsResult: {
      totalRequested: total, successfullyCreated: total - failed, failed,
      errors: indices.map(inputIndex => ({ inputIndex })),
    } } } });
    response.complete();
  };
  return { component, root, model, grouped, manual, response, create, subject, disabled, denied, status, list, members,
    navigate, error, invalidateSchedules, click, control, flush, propose, apply, keep, replace, populate, outcome };
}

describe('Group selection in the exam creator', () => {
  afterEach(() => TestBed.resetTestingModule());

  it.each([false, true])('merges only the roster and binds the final edited rows (session %s)', async session => {
    const { component, apply, model, create, manual, grouped, list, members, disabled, flush } = await setup(session);
    disabled.set(['ManageParticipantGroups', 'PasteParticipants', 'Templates', 'SuggestTitles']);
    const schedule = component['schedule']();
    const rules = component['scoringDraft']();
    const publication = component['publicationDraft']();
    expect(list).not.toHaveBeenCalled();
    await apply();
    expect(members.mock.calls.length).toBeGreaterThanOrEqual(2);
    expect(component['schedule']()).toEqual(schedule);
    expect(component['scoringDraft']()).toEqual(rules);
    expect(component['publicationDraft']()).toEqual(publication);
    expect(model().users).toMatchObject([person(0), person(1), person(2)]);
    expect(component['sessionName']()).toBe('Sitting');
    expect(component['templateConfiguration']()).toBeNull();
    disabled.update(actions => actions.filter(action => action !== 'Templates'));
    expect(component['templateConfiguration']()).not.toHaveProperty('groupRoster');
    expect(JSON.stringify(component['templateConfiguration']())).not.toMatch(/example\.invalid|Spring group/);

    component['removeUser'](0);
    component['refTestForm'].users[0].firstName().value.set('Corrected');
    disabled.set(['ManageParticipantGroups', 'SuggestTitles']);
    component['onUserImport']('Extra Person extra@example.invalid');
    await flush();
    component['onSubmit']();
    const standalone = component['standaloneReview']()?.input;
    const sitting = component['review']()?.input;
    const input = session ? sitting : standalone;
    expect(input).toMatchObject({ title: { name: 'Exam' }, maxTimeInMinutes: 45,
      numberOfQuestions: 5, expectedCreationMarker: 'fresh' });
    const rows = sitting?.rows ?? standalone!.users;
    expect(rows).toHaveLength(3);
    expect(rows[0].firstName).toBe('Corrected');
    expect(rows[2].firstName).toBe('Extra');
    for (const row of rows) {
      expect(Object.keys(row).sort()).toEqual(session
        ? ['email', 'firstName', 'lastName', 'rowKey'] : ['email', 'firstName', 'lastName']);
    }
    expect(input?.groupRoster?.bindings).toEqual(contacts.map((contact, i) => ({
      groupId: group.id, expectedVersion: group.version, memberId: contact.id, expectedMemberVersion: contact.version,
      ...(session ? { rowKey: sitting!.rows[i].rowKey } : { inputIndex: i }),
    })));
    expect(grouped).not.toHaveBeenCalled();
    expect(create).not.toHaveBeenCalled();
    if (session) {
      await component['confirmSession']();
      expect(create).toHaveBeenCalledExactlyOnceWith(input);
    } else {
      component['confirmStandalone']();
      component['confirmStandalone']();
      expect(grouped).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
        fetchPolicy: 'no-cache', variables: { input },
      }));
    }
    expect(manual).not.toHaveBeenCalled();
  });

  it('respects the one-person limit independently of paste, templates and maintenance', async () => {
    const { component, disabled, model, apply, control, flush } = await setup(false, []);
    disabled.set(['CreateBatch', 'PasteParticipants', 'ManageParticipantGroups', 'Templates']);
    await flush();
    expect(component['canAddUsers']()).toBe(false);
    await apply(false);
    expect(model().users).toMatchObject([person(1)]);
    disabled.update(previous => [...previous, 'ImportParticipantGroups']);
    await flush();
    expect(control('groups')).toBeUndefined();
    expect(model().users.some(user => user.email === person(1).email)).toBe(false);
    expect(component['standaloneReview']()).toBeNull();
  });

  it.each([false, true])('preserves manual work and removes revoked contacts and review (session %s)', async session => {
    const { component, apply, model, denied, flush, control, subject, grouped, create } = await setup(session);
    await apply();
    component['onSubmit']();
    expect(component['review']() ?? component['standaloneReview']()).not.toBeNull();
    denied.set([Permissions.ParticipantGroups.View]);
    await flush();
    expect(control('groups')).toBeUndefined();
    expect(model().users).toMatchObject([person(0)]);
    expect(component['review']() ?? component['standaloneReview']()).toBeNull();
    subject.set('different-staff');
    await flush();
    expect(model().users[0].email).toBe('');
    expect(model().title).toBeNull();
    expect(create).not.toHaveBeenCalled();
    expect(grouped).not.toHaveBeenCalled();
  });

  it('distinguishes an unavailable group check from verified loss, with no reselection on regrant', async () => {
    const { component, apply, model, status, disabled, flush, create } = await setup(true);
    await apply();
    component['onSubmit']();
    const review = component['review']();
    expect(review?.input.groupRoster).toBeDefined();
    status.set('unavailable');
    disabled.set(['ImportParticipantGroups']);
    await flush();
    expect(component['review']()).toBe(review);
    await component['confirmSession']();
    expect(create).not.toHaveBeenCalled();
    status.set('ready');
    await flush();
    expect(model().users).toMatchObject([person(0)]);
    expect(component['review']()).toBeNull();
    disabled.set([]);
    await flush();
    expect(component['groupState']()).toBeNull();
    expect(model().users).toMatchObject([person(0)]);
  });

  it.each([false, true])('forgets revoked contacts before capabilities return (session %s)', async session => {
    const { component, apply, model, status, denied, flush, create, grouped } = await setup(session);
    await apply();
    component['onSubmit']();
    expect(component['review']() ?? component['standaloneReview']()).not.toBeNull();
    status.set('loading');
    denied.set([Permissions.ParticipantGroups.View]);
    await flush();
    expect(component['groupState']()).toBeNull();
    expect(component['review']() ?? component['standaloneReview']()).toBeNull();
    expect(model().users).toMatchObject([person(0)]);
    status.set('unavailable');
    denied.set([]);
    await flush();
    status.set('ready');
    await flush();
    expect(model().users).toMatchObject([person(0)]);
    expect(component['groupState']()).toBeNull();
    await component['confirmSession']();
    component['confirmStandalone']();
    expect(create).not.toHaveBeenCalled();
    expect(grouped).not.toHaveBeenCalled();
  });

  it('keeps only the failed member and its binding when the mailbox is shared', async () => {
    const existing = { ...person(0), email: person(2).email };
    const { component, propose, keep, click, control, model, outcome, flush, invalidateSchedules } =
      await setup(false, [existing]);
    await propose();
    expect(control('apply').disabled).toBe(true);
    await keep();
    await click('apply');
    await vi.waitFor(() => expect(model().users).toHaveLength(3));
    component['onSubmit']();
    const first = component['standaloneReview']()!.input;
    expect(first.groupRoster?.resolutions).toHaveLength(1);
    component['confirmStandalone']();
    outcome([2]);
    await flush();
    expect(invalidateSchedules).toHaveBeenCalledOnce();
    expect(model().users).toMatchObject([person(2)]);
    component['onSubmit']();
    const again = component['standaloneReview']()!.input.groupRoster;
    expect(again?.bindings).toMatchObject([{ memberId: contacts[1].id, inputIndex: 0 }]);
    expect(again?.resolutions ?? []).toHaveLength(0);
  });

  it.each([[[-1]], [[3]], [[1, 1]], [[]]])('refuses to infer failure identity from invalid indices %j', async indices => {
    const { component, apply, outcome, flush, grouped, manual, navigate } = await setup(false);
    await apply();
    component['onSubmit']();
    component['confirmStandalone']();
    outcome(indices, 3, Math.max(1, indices.length));
    await flush();
    expect(component['submissionError']()).toBeTruthy();
    component['onSubmit']();
    component['confirmStandalone']();
    expect(grouped).toHaveBeenCalledOnce();
    expect(manual).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('never retries a grouped standalone request after a lost response', async () => {
    const { component, apply, response, flush, grouped, manual } = await setup(false);
    await apply();
    component['onSubmit']();
    component['confirmStandalone']();
    response.error(new Error('interrupted'));
    await flush();
    expect(component['submissionError']()).toBeTruthy();
    expect(component['standaloneReview']()).toBeNull();
    component['confirmStandalone']();
    expect(grouped).toHaveBeenCalledOnce();
    expect(manual).not.toHaveBeenCalled();
  });

  it('offers receipt recovery using the exact same request after a lost session response', async () => {
    const { component, apply, create, flush, disabled } = await setup(true);
    await apply();
    create.mockRejectedValueOnce(new Error('interrupted'));
    component['onSubmit']();
    const input = component['review']()!.input;
    await component['confirmSession']();
    expect(component['submissionError']()).toBe('examReview.uncertain');
    disabled.update(actions => [...actions, 'ImportParticipantGroups']);
    await flush();
    await component['confirmSession']();
    expect(create).toHaveBeenCalledTimes(2);
    expect(create.mock.calls[0][0]).toBe(input);
    expect(create.mock.calls[1][0]).toBe(input);
    expect(create.mock.calls[1][1]).toBe(true);
    expect(input.groupRoster?.bindings).toHaveLength(2);
  });

  it('keeps the previous member bound when a repeat is skipped, including after a draft edit', async () => {
    const { component, apply, propose, click, model, control, flush } = await setup(false);
    await apply(false);
    component['refTestForm'].users[1].firstName().value.set('Edited');
    await flush();
    await propose(false);
    expect(control('apply').disabled).toBe(true);
    await click('skip', 2);
    await click('apply');
    await vi.waitFor(() => expect(control('apply')).toBeUndefined());
    expect(model().users).toMatchObject([person(0), { ...person(1), firstName: 'Edited' }]);
    component['onSubmit']();
    expect(component['standaloneReview']()?.input.groupRoster?.bindings)
      .toMatchObject([{ memberId: contacts[0].id, inputIndex: 1 }]);
  });

  it('rejects late reads if another edit changes the draft during Apply', async () => {
    const { component, model, propose, control, flush, members, root } = await setup(false);
    const delayed = new Subject<{ data: { participantGroupMembers: { items: typeof contacts; hasMore: boolean } } }>();
    await propose();
    members.mockReturnValueOnce(delayed);
    control('apply').click();
    await flush();
    component['onSubmit']();
    expect(component['standaloneReview']()).toBeNull();
    model.update(value => ({ ...value, maxTimeInMinutes: 66 }));
    await flush();
    delayed.next({ data: { participantGroupMembers: { items: contacts, hasMore: false } } });
    delayed.complete();
    await flush();
    expect(root.querySelector('app-group-picker')).toBeNull();
    expect(model().maxTimeInMinutes).toBe(66);
    expect(model().users).toMatchObject([person(0)]);
  });

  it('revokes an acknowledgement when a compared name changes, even with the same address', async () => {
    const { component, propose, keep, click, control, model, flush } =
      await setup(true, [{ ...person(0), email: person(2).email }]);
    await propose();
    await keep();
    await click('apply');
    await vi.waitFor(() => expect(model().users).toHaveLength(3));
    component['refTestForm'].users[0].firstName().value.set('Another');
    await flush();
    component['onSubmit']();
    expect(component['review']()).toBeNull();
    expect(control('review-groups')).toBeDefined();
  });

  it('does not keep a revoked contact for session replay', async () => {
    const { component, apply, create, flush, denied, model } = await setup(true);
    await apply();
    create.mockRejectedValueOnce(new Error('interrupted'));
    component['onSubmit']();
    await component['confirmSession']();
    denied.set([Permissions.ParticipantGroups.View]);
    await flush();
    expect(component['review']()).toBeNull();
    expect(model().users.some(row => row.email === person(1).email)).toBe(false);
    await component['confirmSession']();
    expect(create).toHaveBeenCalledOnce();
  });

  it.each([false, true])('reopens server-only conflicts against exactly the submitted rows (session %s)', async session => {
    const { component, apply, create, response, control, flush, keep, click, model } = await setup(session);
    await apply();
    component['onSubmit']();
    if (session) {
      const keys = component['review']()!.input.rows.slice(1).map(row => row.rowKey);
      create.mockRejectedValueOnce(new RosterRefusal('ROSTER_REVIEW_REQUIRED', [{ code: 'ROSTER_NAMESAKE', keys }]));
      await component['confirmSession']();
    } else {
      component['confirmStandalone']();
      response.error(new CombinedGraphQLErrors({ errors: [{ message: 'refused', extensions: {
        code: 'ROSTER_REVIEW_REQUIRED', problems: [{ code: 'ROSTER_NAMESAKE', positions: [1, 2] }],
      } }] }));
    }
    await flush();
    expect(model().users).toMatchObject([person(0), person(1), person(2)]);
    expect(component['review']() ?? component['standaloneReview']()).toBeNull();
    if (!control('apply') && control('review-groups')) await click('review-groups');
    await vi.waitFor(async () => { await flush(); expect(control('apply')?.disabled).toBe(true); });
    await keep();
    await click('apply');
    await vi.waitFor(() => expect(control('apply')).toBeUndefined());
    component['onSubmit']();
    const reviewed = component['review']()?.input ?? component['standaloneReview']()?.input;
    expect(reviewed?.groupRoster?.resolutions).toMatchObject([{ code: 'ROSTER_NAMESAKE',
      rows: [{ firstName: 'Row 1' }, { firstName: 'Row 2' }] }]);
  });

  it('cannot resubmit unchanged rows from a stale selection or silently make them manual', async () => {
    const { component, apply, create, flush, model } = await setup(true);
    await apply();
    create.mockRejectedValueOnce(new RosterRefusal('GROUP_SELECTION_STALE'));
    component['onSubmit']();
    await component['confirmSession']();
    await flush();
    expect(component['review']()).toBeNull();
    expect(model().users[0]).toMatchObject(person(0));
    component['onSubmit']();
    await component['confirmSession']();
    expect(create).toHaveBeenCalledOnce();
  });

  it.each([false, true])('clears bindings on template replacement and preserves applied configuration on import (session %s)', async session => {
    const { component, apply, replace, populate, model, flush, create, grouped } = await setup(session);
    await apply();
    replace();
    await flush();
    expect(model().users).toMatchObject([{ firstName: '', lastName: '', email: '' }]);
    expect(model().numberOfQuestions).toBe(8);
    expect(model().title).toBeNull();
    populate();
    component['onSubmit']();
    const manual = component['review']()?.input ?? component['standaloneReview']()?.input;
    expect(manual).toBeDefined();
    expect(manual?.groupRoster).toBeFalsy();
    component['editSession']();
    replace();
    component['sessionName'].set('Configured');
    model.update(value => ({ ...value, title: { name: 'Final' } }));
    await flush();
    await apply(false);
    component['onSubmit']();
    const reviewed = component['review']()?.input ?? component['standaloneReview']()?.input;
    expect(reviewed).toMatchObject({ title: { name: 'Final' }, numberOfQuestions: 8,
      maxTimeInMinutes: 30, groupRoster: { bindings: [{ memberId: contacts[0].id }] } });
    expect(grouped).not.toHaveBeenCalled();
    expect(create).not.toHaveBeenCalled();
  });
});

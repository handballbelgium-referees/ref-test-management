import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { Subject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import {
  CreateRefTestTemplateGQL, CreateRefTestTemplateInput, GetRefTestTemplatesGQL, PreviewRefTestTemplateGQL,
  RetireRefTestTemplateGQL, UpdateRefTestTemplateGQL,
} from '../../../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { FeatureCapabilities } from '../../../services/feature-capabilities';
import { TemplateData, TemplateError } from './template-data';

const item = { id: '00000000-0000-0000-0000-000000000001', name: 'Spring', version: '9007199254740993' };
const page = { items: [item], hasMore: false };
const save: CreateRefTestTemplateInput = {
  inSession: false, name: item.name, expectedCreationMarker: 'current',
  configuration: {
    selection: 'SHARED_RANDOM', numberOfQuestions: 20, maxTimeInMinutes: 45,
    invitationMode: 'AT_OPENING', sendAutomatedResults: false,
  },
};
const selection = { inSession: false, id: item.id, expectedVersion: item.version };
const success = { id: item.id, version: '9007199254740994', errorCode: null, problems: [] };
const options = {
  fetchPolicy: 'no-cache', errorPolicy: 'none',
  context: { queryDeduplication: false, templateSignal: expect.any(AbortSignal) },
};
const grants = [...ExamSessionAccess.create, Permissions.Templates.View, Permissions.Templates.Edit];

function setup() {
  const status = signal('ready');
  let suspend!: () => void;
  let end!: () => void;
  const lifetime = new AbortController();
  const session = {
    lifetime: lifetime.signal,
    notice: signal(''),
    locked: signal(false),
    onSuspend: (callback: () => void) => { suspend = callback; return () => {}; },
    onRetire: (callback: () => void) => { end = callback; return () => {}; },
  };
  const permissions = signal<string[]>(grants);
  const user = signal({ sub: 'staff' });
  const authenticationState = signal({ status: 'authenticated' });
  const disabled = signal<string[]>([]);
  const requests: Subject<unknown>[] = [];
  function operation() {
    return vi.fn((_options: { context: { templateSignal: AbortSignal } }) => {
      const request = new Subject<unknown>();
      requests.push(request);
      return request.asObservable();
    });
  }
  const list = operation();
  const preview = operation();
  const create = operation();
  const update = operation();
  const retire = operation();
  TestBed.configureTestingModule({
    providers: [
      TemplateData,
      { provide: Auth, useValue: { user, authenticationState, session } },
      { provide: PermissionsService, useValue: {
        permissions, hasPermission: (key: string) => permissions().includes(key),
      } },
      { provide: FeatureCapabilities, useValue: { status, has: (key: string) => !disabled().includes(key) } },
      { provide: GetRefTestTemplatesGQL, useValue: { fetch: list } },
      { provide: PreviewRefTestTemplateGQL, useValue: { fetch: preview } },
      { provide: CreateRefTestTemplateGQL, useValue: { mutate: create } },
      { provide: UpdateRefTestTemplateGQL, useValue: { mutate: update } },
      { provide: RetireRefTestTemplateGQL, useValue: { mutate: retire } },
    ],
  });
  const data = TestBed.inject(TemplateData);
  TestBed.tick();
  return { data, user, authenticationState, permissions, disabled, requests, list, preview, create, update, retire,
    status, session, suspend, end, lifetime };
}

describe('TemplateData', () => {
  it('keeps an authorized draft during a capability outage but does not use a suspended preview', async () => {
    const { data, status, permissions, disabled, session, suspend, requests, preview } = setup();
    const owner = data.accessKey();
    const pending = data.preview(false, item);
    session.locked.set(true);
    suspend();
    permissions.set([...grants, Permissions.AuditLogs.View]);
    status.set('loading');
    disabled.set(['Templates']);
    expect(data.accessKey()).toBe(owner);
    expect(requests[0].observed).toBe(false);
    await expect(pending).resolves.toBeNull();
    expect(preview.mock.calls[0][0].context.templateSignal.aborted).toBe(true);
    session.locked.set(false);
    status.set('unavailable');
    expect(data.accessKey()).toBe(owner);
    await expect(data.preview(false, item)).resolves.toBeNull();
    expect(preview).toHaveBeenCalledOnce();
    status.set('ready');
    expect(data.accessKey()).toBeNull();
  });

  it.each(['uncertain', 'notSent'])('classifies a suspended template save as %s without replay', async notice => {
    const { data, session, suspend, create, requests, lifetime } = setup();
    const pending = data.create(save);
    session.locked.set(true);
    suspend();
    session.notice.set(notice);
    lifetime.abort();
    requests[0].next({ data: { createRefTestTemplate: success } });
    if (notice === 'uncertain') {
      await expect(pending).rejects.toEqual(new TemplateError('TEMPLATE_UNCONFIRMED'));
    } else {
      await expect(pending).resolves.toBeNull();
    }
    session.locked.set(false);
    TestBed.tick();
    expect(data.saving()).toBe(false);
    expect(create.mock.calls[0][0].context.templateSignal.aborted).toBe(true);
    expect(create).toHaveBeenCalledOnce();
  });

  it('cannot accept a completed template save after retirement with unchanged grants', async () => {
    const { data, end, requests, create } = setup();
    const pending = data.create(save);
    requests[0].next({ data: { createRefTestTemplate: success } });
    end();
    expect(data.accessKey()).toBeNull();
    await expect(pending).resolves.toBeNull();
    expect(data.saving()).toBe(false);
    expect(create).toHaveBeenCalledOnce();
  });

  it('does nothing on setup and requires the destination, approval, view and edit grants separately', async () => {
    const { data, permissions, disabled, requests, authenticationState } = setup();
    expect(data.canEdit(true)).toBe(true);
    disabled.set(['Templates']);
    await expect(data.list(false)).rejects.toMatchObject({ code: 'TEMPLATE_FORBIDDEN' });
    disabled.set(['CreateSessions']);
    expect(data.canView(false)).toBe(true);
    expect(data.canView(true)).toBe(false);
    disabled.set(['SubmitForApproval']);
    expect(data.canView(false)).toBe(false);
    permissions.set([...grants, Permissions.RefTests.Approve]);
    expect(data.canView(false)).toBe(true);
    disabled.set([]);
    permissions.set([Permissions.RefTests.Create, Permissions.Templates.Edit]);
    await expect(data.create(save)).rejects.toMatchObject({ code: 'TEMPLATE_FORBIDDEN' });
    permissions.set([Permissions.RefTests.Create, Permissions.Templates.View]);
    expect(data.canView(false)).toBe(true);
    await expect(data.preview(true, item)).rejects.toMatchObject({ code: 'TEMPLATE_FORBIDDEN' });
    await expect(data.update({ ...save, ...selection })).rejects.toMatchObject({ code: 'TEMPLATE_FORBIDDEN' });
    await expect(data.retire(selection)).rejects.toMatchObject({ code: 'TEMPLATE_FORBIDDEN' });
    authenticationState.set({ status: 'checking' });
    expect(data.canView(false)).toBe(false);
    expect(requests).toHaveLength(0);
  });

  it('requests only the selected destination and discards a completed page superseded by a new search', async () => {
    const { data, requests, list, preview } = setup();
    const stale = data.list(false);
    expect(list).toHaveBeenCalledWith({ ...options, variables: { inSession: false, search: '', offset: 0, limit: 20 } });
    requests[0].next({ data: { refTestTemplates: page } });
    const latest = data.list(true, 'Spring', 20, 10);
    expect(list).toHaveBeenLastCalledWith({
      ...options, variables: { inSession: true, search: 'Spring', offset: 20, limit: 10 },
    });
    requests[1].next({ data: { refTestTemplates: page } });
    await expect(stale).resolves.toBeNull();
    await expect(latest).resolves.toEqual(page);
    expect(preview).not.toHaveBeenCalled();
  });

  it('cancels the previous preview and binds the response to the exact string version and ID', async () => {
    const { data, requests, preview } = setup();
    const first = data.preview(false, item);
    expect(preview).toHaveBeenCalledWith({ ...options, variables: selection });
    const next = data.preview(true, item);
    expect(requests[0].observed).toBe(false);
    requests[1].next({ data: { previewRefTestTemplate: { ...item, version: '9007199254740992' } } });
    await expect(first).resolves.toBeNull();
    await expect(next).rejects.toMatchObject({ code: 'TEMPLATE_CONFLICT' });
    const other = data.preview(true, item);
    requests[2].next({ data: { previewRefTestTemplate: { ...item, id: 'different' } } });
    await expect(other).rejects.toMatchObject({ code: 'TEMPLATE_CONFLICT' });
    const fresh = data.preview(true, item);
    requests[3].next({ data: { previewRefTestTemplate: item } });
    await expect(fresh).resolves.toEqual(item);
  });

  it('unsubscribes on close, identity switch, capability loss, permission loss and destruction', async () => {
    const { data, requests, user, disabled, permissions, preview } = setup();
    const actions = [
      () => data.close(),
      () => user.set({ sub: 'other' }),
      () => disabled.set(['LookupQuestions']),
      () => permissions.set(grants.filter(grant => grant !== Permissions.Templates.Edit)),
      () => TestBed.resetTestingModule(),
    ];
    for (const [index, cancel] of actions.entries()) {
      const pending = data.preview(false, item);
      const signal = preview.mock.calls[index][0].context.templateSignal as AbortSignal;
      expect(signal.aborted).toBe(false);
      expect(requests[index].observed).toBe(true);
      cancel();
      if (index !== actions.length - 1) TestBed.tick();
      expect(requests[index].observed).toBe(false);
      await expect(pending).resolves.toBeNull();
      expect(signal.aborted).toBe(true);
    }
  });

  it('ignores a late write response on a grant change, even before the next render', async () => {
    const { data, permissions, requests } = setup();
    const pending = data.create(save);
    requests[0].next({ data: { createRefTestTemplate: success } });
    permissions.set([]);
    await expect(pending).resolves.toBeNull();
    expect(data.saving()).toBe(false);
  });

  it('waits for one receipt, blocks duplicate writes and never refetches a protected preview', async () => {
    const { data, requests, create, update, retire, list, preview } = setup();
    const pending = data.create(save);
    expect(create).toHaveBeenCalledWith({ ...options, variables: { input: save } });
    requests[0].next({ loading: true });
    expect(data.saving()).toBe(true);
    await expect(data.create(save)).resolves.toBeNull();
    await expect(data.retire(selection)).resolves.toBeNull();
    expect(create).toHaveBeenCalledOnce();
    expect(retire).not.toHaveBeenCalled();
    requests[0].next({ data: { createRefTestTemplate: success } });
    const receipt = { id: success.id, version: success.version };
    await expect(pending).resolves.toEqual(receipt);
    expect(data.saving()).toBe(false);

    const revised = { ...save, ...selection };
    const replacement = data.update(revised);
    expect(update).toHaveBeenCalledWith({ ...options, variables: { input: revised } });
    requests[1].next({ data: { updateRefTestTemplate: success } });
    await expect(replacement).resolves.toEqual(receipt);
    const removal = data.retire(selection);
    expect(retire).toHaveBeenCalledWith({ ...options, variables: { input: selection } });
    requests[2].next({ data: { retireRefTestTemplate: success } });
    await expect(removal).resolves.toEqual(receipt);
    expect(list).not.toHaveBeenCalled();
    expect(preview).not.toHaveBeenCalled();
  });

  it('returns only typed refusals and field positions without leaking provider text', async () => {
    const { data, requests } = setup();
    const rejected = data.create(save);
    const code = 'REFTEST_QUESTIONS_MISSING';
    const problems = [{ field: 'questions', code, position: 2 }];
    requests[0].next({ data: { createRefTestTemplate: { id: null, version: null, errorCode: code, problems } } });
    await expect(rejected).rejects.toMatchObject({ code, problems });
    const unavailable = data.list(true);
    requests[1].error(new Error('TEMPLATE_NOT_FOUND'));
    await expect(unavailable).rejects.toEqual(new TemplateError('TEMPLATE_UNAVAILABLE'));
    const conflict = data.preview(false, item);
    requests[2].error(new CombinedGraphQLErrors({
      errors: [{ message: 'untrusted text', extensions: { code: 'TEMPLATE_CONFLICT' } }],
    }));
    await expect(conflict).rejects.toEqual(new TemplateError('TEMPLATE_CONFLICT'));
  });

  it.each(['transport', 'empty', 'unknown', 'TEMPLATE_UNCONFIRMED', 'mismatched'])(
    'does not retry or report success for an unconfirmed write (%s)', async kind => {
      const { data, requests, retire } = setup();
      const pending = data.retire(selection);
      if (kind === 'transport') requests[0].error(new Error('TEMPLATE_CONFLICT'));
      else if (kind === 'empty') requests[0].complete();
      else requests[0].next({ data: { retireRefTestTemplate: kind === 'mismatched'
        ? { ...success, id: 'different' } : { id: null, version: null, errorCode: kind, problems: [] } } });
      await expect(pending).rejects.toEqual(new TemplateError('TEMPLATE_UNCONFIRMED'));
      expect(retire).toHaveBeenCalledOnce();
      expect(data.saving()).toBe(false);
    },
  );
});

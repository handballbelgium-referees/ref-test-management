import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, Subject, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import {
  AddExamSessionEntriesGQL, CreateExamSessionGQL, ExamSessionsInvalidatedGQL, GetExamSessionGQL,
  GetExamSessionResultsGQL, GetExamSessionsGQL, RetryExamSessionEntriesGQL,
} from '../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { RefTestCacheUpdater } from '../ref-tests/services/ref-test-cache-updater';
import { type FeatureAction, FeatureCapabilities } from '../services/feature-capabilities';
import { ExamSessionData } from './exam-session-data';

const ref = Permissions.RefTests;
const sessionId = crypto.randomUUID();
const addInput = { sessionId, requestId: crypto.randomUUID(), expectedVersion: 1, rows: [] };
const createInput = {
  name: 'Session', title: { name: 'Title' }, rows: [], requestId: crypto.randomUUID(),
  numberOfQuestions: 20, maxTimeInMinutes: 45, selection: 'SHARED_RANDOM' as const,
};

function setup() {
  const permissions = signal<string[]>([...ExamSessionAccess.create, ref.Approve, ref.AddExamSessionEntries,
    ref.RetryExamSessionEntries, ref.RescheduleExamSession]);
  const actions = signal<FeatureAction[]>([]);
  const status = signal('ready');
  const receipt = { sessionId, version: 1, replayed: true, rows: [], accepted: 1, failed: 0 };
  const command = (operation: string) => vi.fn().mockReturnValue(of({
    loading: false, data: { [operation]: { examSessionReceipt: receipt } },
  }));
  const create = command('createExamSession');
  const add = command('addExamSessionEntries');
  const retry = command('retryExamSessionEntries');
  const fetch = vi.fn().mockReturnValue(of({ data: { examSession: { id: sessionId } } }));
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: FeatureCapabilities, useValue: { status, has: (action: FeatureAction) => actions().includes(action) } },
      { provide: Auth, useValue: { isAuthenticated: signal(true), user: signal({ sub: 'staff' }) } },
      { provide: PermissionsService, useValue: {
        permissions, hasPermission: (key: string) => permissions().includes(key), refresh: vi.fn(),
      } },
      { provide: RefTestCacheUpdater, useValue: { invalidateSchedules: vi.fn(), clearSchedules: vi.fn() } },
      { provide: GetExamSessionGQL, useValue: { fetch } },
      { provide: GetExamSessionResultsGQL, useValue: {} },
      { provide: GetExamSessionsGQL, useValue: {} },
      { provide: ExamSessionsInvalidatedGQL, useValue: {} },
      { provide: CreateExamSessionGQL, useValue: { mutate: create } },
      { provide: AddExamSessionEntriesGQL, useValue: { mutate: add } },
      { provide: RetryExamSessionEntriesGQL, useValue: { mutate: retry } },
    ],
  });
  return { data: TestBed.inject(ExamSessionData), actions, status, permissions, create, add, retry, receipt, fetch };
}

describe('Session command capabilities', () => {
  it('requires a new proposal path while keeping retries and prior receipt authorization separate', async () => {
    const { data, actions, permissions, create, add } = setup();
    permissions.update(current => current.filter(grant => grant !== ref.Approve));
    actions.set(['CreateSessions', 'AddSessionEntries']);
    await expect(data.create(createInput)).rejects.toThrow('FEATURE_DISABLED');
    await expect(data.add(addInput)).rejects.toThrow('FEATURE_DISABLED');
    await expect(data.create({ ...createInput, publicationOverride: {
      score: 'IMMEDIATE', review: 'SESSION_CLOSE',
    } }, true)).rejects.toThrow('EXAM_SESSION_DENIED');
    expect(create).not.toHaveBeenCalled();
    expect(add).not.toHaveBeenCalled();
    actions.update(current => [...current, 'SubmitForApproval']);
    await data.add(addInput);
    expect(add).toHaveBeenCalledOnce();
  });

  it('keeps new sessions, additions and retries independent during feature loss and outages', async () => {
    const { data, actions, status, create, add, retry } = setup();
    actions.set(['AddSessionEntries']);
    await expect(data.create(createInput)).rejects.toThrow('FEATURE_DISABLED');
    expect(create).not.toHaveBeenCalled();
    await data.add(addInput);
    actions.set(['CreateSessions']);
    await expect(data.add(addInput)).rejects.toThrow('FEATURE_DISABLED');
    actions.set([]);
    status.set('unavailable');
    await expect(data.add(addInput)).rejects.toThrow('SETTINGS_UNAVAILABLE');
    expect(add).toHaveBeenCalledOnce();
    await data.retry({ sessionId, requestId: crypto.randomUUID(), rows: [] });
    expect(retry).toHaveBeenCalledOnce();
  });

  it('recovers the identical request after capability loss but never bypasses revoked grants', async () => {
    const { data, actions, permissions, create, add, receipt } = setup();
    actions.set(['CreateSessions', 'AddSessionEntries']);
    create.mockReturnValueOnce(throwError(() => new Error()));
    add.mockReturnValueOnce(throwError(() => new Error()));
    await expect(data.create(createInput)).rejects.toThrow('EXAM_SESSION_RETRYABLE');
    await expect(data.add(addInput)).rejects.toThrow('EXAM_SESSION_RETRYABLE');
    actions.set([]);
    await expect(data.create(createInput, true)).resolves.toEqual(receipt);
    await expect(data.add(addInput, true)).resolves.toEqual(receipt);
    for (const command of [create, add]) {
      expect(command.mock.calls[0][0].variables.input).toBe(command.mock.calls[1][0].variables.input);
    }
    permissions.set([...ExamSessionAccess.detail]);
    await expect(data.create(createInput, true)).rejects.toThrow('EXAM_SESSION_DENIED');
    await expect(data.add(addInput, true)).rejects.toThrow('EXAM_SESSION_DENIED');
    expect(add).toHaveBeenCalledTimes(2);
    expect(create).toHaveBeenCalledTimes(2);
    expect(data.takeReceipt(sessionId)).toBeNull();
  });

  it('preserves an acknowledged in-flight receipt and requests only authorized session controls', async () => {
    const { data, actions, create, receipt, fetch } = setup();
    actions.set(['CreateSessions', 'MoveAttemptWindow']);
    await data.detail(sessionId, null);
    expect(fetch.mock.calls[0][0].variables.includeScheduleAction).toBe(false);
    const pending = new Subject<unknown>();
    create.mockReturnValueOnce(pending);
    const request = data.create(createInput);
    actions.set(['MoveSessionWindow']);
    pending.next({ data: { createExamSession: { examSessionReceipt: receipt } } });
    await expect(request).resolves.toEqual(receipt);
    expect(data.takeReceipt(sessionId)).toEqual(receipt);
    await data.detail(sessionId, null);
    expect(fetch.mock.calls[1][0].variables.includeScheduleAction).toBe(true);
  });
});

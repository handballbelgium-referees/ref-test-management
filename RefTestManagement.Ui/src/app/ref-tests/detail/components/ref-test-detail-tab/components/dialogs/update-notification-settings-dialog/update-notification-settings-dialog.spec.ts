import { TestBed } from '@angular/core/testing';
import { afterEach, expect, it, vi } from 'vitest';
import { UpdateNotificationSettingsDialog } from './update-notification-settings-dialog';

afterEach(() => TestBed.resetTestingModule());

it('merges two successive settings reads and blocks writes while ineligible or awaiting recovery', () => {
  TestBed.overrideComponent(UpdateNotificationSettingsDialog, { set: { imports: [], template: '' } });
  const fixture = TestBed.createComponent(UpdateNotificationSettingsDialog);
  const initial = {
    id: 'one', editRevision: '1', status: 'PENDING', sendInvitationsAutomatically: false,
    sendResultsAutomatically: false, invitationSent: false, resultsSent: false,
  };
  const set = (key: string, value: unknown) => {
    fixture.componentRef.setInput(key, value);
    fixture.detectChanges();
  };
  fixture.componentRef.setInput('show', true);
  fixture.componentRef.setInput('loading', false);
  fixture.componentRef.setInput('allowed', true);
  fixture.componentRef.setInput('fields', { invitations: true, results: true, available: true });
  set('initialData', initial);
  const dialog = fixture.componentInstance;
  const emit = vi.fn();
  dialog['confirm'].subscribe(emit);
  dialog['settingsForm'].sendResultsAutomatically().value.set(true);
  const updated = { ...initial, sendInvitationsAutomatically: true, editRevision: '2' };
  set('initialData', updated);
  set('initialData', { ...updated, delivery: { invitation: 'processing' } });
  dialog['onSave']();
  set('initialData', { ...updated, editRevision: '3', delivery: { invitation: 'queued' } });
  for (const flag of ['refreshing', 'failed', 'loading', 'allowed']) {
    set(flag, flag !== 'allowed');
    dialog['onSave']();
    set(flag, flag === 'allowed');
  }
  expect(emit).not.toHaveBeenCalled();
  dialog['onSave']();
  expect(emit).toHaveBeenCalledWith({
    id: 'one', expectedRevision: '3', sendResultsAutomatically: true, sendInvitationsAutomatically: true,
  });
  set('initialData', { ...updated, editRevision: '4', resultsSent: true });
  dialog['onSave']();
  expect(emit).toHaveBeenCalledTimes(1);
  expect(dialog['edit'].conflict()).toBe(true);
});

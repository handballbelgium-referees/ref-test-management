import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NEVER } from 'rxjs';
import { expect, it, vi } from 'vitest';
import { GetScoreConfigurationGQL } from '../../../../../../graphql/generated';
import { PermissionsService } from '../../../../auth/services/permissions';
import { RefTestDetailData } from '../../services/ref-test-detail-data';
import { RefTestDetailOperationManager } from '../../services/ref-test-detail-operation-manager';
import { RefTestDetailTab } from './ref-test-detail-tab';

it('rechecks the current grant and delivery flags on notification confirmation', () => {
  const confirm = vi.fn();
  const allowed = signal(true);
  const eligibility = signal({ invitationSent: true, resultsSent: false, status: 'IN_PROGRESS' });
  const closed = { show: () => false };
  const manager = {
    updateRefTestDetailsDialog: closed, updateRefTestConfigurationDialog: closed,
    updateRefTestNotificationSettingsDialog: { ...closed, confirm },
  };
  TestBed.overrideComponent(RefTestDetailTab, { set: { imports: [], template: '', providers: [
    { provide: PermissionsService, useValue: { hasPermission: allowed } },
    { provide: GetScoreConfigurationGQL, useValue: { watch: () => ({ valueChanges: NEVER }) } },
    { provide: RefTestDetailData, useValue: { eligibility, verifyingAccess: () => false, editing: signal(false) } },
    { provide: RefTestDetailOperationManager, useValue: manager },
  ] } });
  const tab = TestBed.createComponent(RefTestDetailTab).componentInstance;
  const submit = () => tab['confirmUpdateNotificationSettings']({
    id: 'one', expectedRevision: '1', sendResultsAutomatically: true,
  });
  expect(tab['notificationAccess']().results).toBe(true);
  allowed.set(false);
  submit();
  eligibility.update(record => ({ ...record, resultsSent: true }));
  allowed.set(true);
  submit();
  expect(confirm).not.toHaveBeenCalled();
  eligibility.update(record => ({ ...record, resultsSent: false }));
  submit();
  expect(confirm).toHaveBeenCalledTimes(1);
});

import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { UpdateRefTestDetailsInput } from '../../../../../../../../../graphql/generated';
import { Permissions } from '../../../../../../../auth/models/permissions';
import { StaffSession } from '../../../../../../../auth/services/staff-session';
import { PermissionsService } from '../../../../../../../auth/services/permissions';
import { Banner, IsolatedBannerManager } from '../../../../../../../services/banner';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { RefTestDetailOperationManager } from '../../../../../services/ref-test-detail-operation-manager';
import { UpdateDetailsDialog } from './update-details-dialog';

describe('UpdateDetailsDialog', () => {
  const { ViewDetail, UpdateDetails, SendInvitations } = Permissions.RefTests;
  const permissions = signal<string[]>([]);
  const features = signal<string[]>([]);
  const status = signal('ready');
  const correctionFailure = signal<{ dialog: IsolatedBannerManager; code: string } | null>(null);
  const corrected = 'corrected@example.invalid';
  const participant = { id: 'target', firstName: 'Test', lastName: 'Fixture', email: 'shared@example.invalid' };
  const attempt = {
    ...participant, version: 7, status: 'PENDING', invitationSent: true, isAnonymized: false,
    startedAt: null, completedAt: null, schedule: { startBeforeUtc: '2099-01-02T10:00:00Z' },
  };
  const confirmed = vi.fn<(input: UpdateRefTestDetailsInput) => void>();
  const cancelled = vi.fn();
  let fixture: ComponentFixture<UpdateDetailsDialog>;
  let root: HTMLElement;
  let dialog: IsolatedBannerManager;

  beforeEach(() => {
    vi.clearAllMocks();
    status.set('ready');
    permissions.set([ViewDetail, UpdateDetails, SendInvitations]);
    // Neither discretionary rotation nor live updates is needed to correct an address.
    features.set(['RequestInvitations', 'DispatchInvitations']);
    correctionFailure.set(null);
    TestBed.configureTestingModule({
      imports: [UpdateDetailsDialog],
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: PermissionsService, useValue: { hasPermission: (key: string) => permissions().includes(key) } },
        { provide: StaffSession, useValue: {
          phase: () => 'ready', onRetire: () => () => {}, locked: () => false, fresh: () => true,
        } },
        { provide: FeatureCapabilities, useValue: { status, has: (key: string) => features().includes(key) } },
        { provide: RefTestDetailOperationManager, useValue: { correctionFailure } },
      ],
    });
    dialog = TestBed.inject(Banner).createIsolated();
    fixture = TestBed.createComponent(UpdateDetailsDialog);
    root = fixture.nativeElement;
    fixture.componentRef.setInput('initialData', attempt);
    fixture.componentRef.setInput('show', true);
    fixture.componentRef.setInput('loading', false);
    fixture.componentRef.setInput('bannerManager', dialog);
    fixture.componentInstance['confirm'].subscribe(confirmed);
    fixture.componentInstance['cancel'].subscribe(cancelled);
    fixture.detectChanges();
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  const field = (id: string) => root.querySelector<HTMLInputElement>('#' + id)!;
  const save = () => root.querySelector<HTMLButtonElement>('[role="dialog"] > div:last-child button:last-child')!;
  function edit(id: string, value: string) {
    const input = field(id);
    input.value = value;
    input.dispatchEvent(new Event('input', { bubbles: true }));
    fixture.detectChanges();
  }
  function click(id: string) {
    root.querySelector<HTMLElement>('#' + id)!.click();
    fixture.detectChanges();
  }
  function requestReplacement() {
    edit('participantEmail', corrected);
    click('confirmSameParticipant');
    click('resendInvitation');
    expect(save().disabled).toBe(false);
  }

  it.each([participant.email, '  SHARED@example.invalid  '])('allows a name edit for %s without renewal', email => {
    edit('participantFirstName', 'Changed');
    edit('participantEmail', email);
    expect(field('confirmSameParticipant')).toBeNull();
    expect(field('resendInvitation')).toBeNull();
    expect(root.querySelector('[role="alert"]')).toBeNull();
    save().click();
    expect(confirmed).toHaveBeenCalledExactlyOnceWith({
      ...participant, firstName: 'Changed', email: email.trim(), expectedVersion: 7,
      confirmSameParticipant: false, resendInvitation: false,
    });
  });

  it('warns about revocation and prior commitments before an explicitly confirmed correction', () => {
    edit('participantEmail', corrected);
    const warning = root.querySelector('[role="alert"]');
    expect(warning?.textContent).toContain('ref_tests.detail.edit_participant.revoke');
    expect(warning?.textContent).toContain('ref_tests.detail.edit_participant.queued');
    for (const id of ['confirmSameParticipant', 'resendInvitation']) {
      expect(field(id).type).toBe('checkbox');
      expect(field(id).checked).toBe(false);
      expect(field(id).labels?.[0]?.textContent?.trim()).toBeTruthy();
    }
    expect(save().disabled).toBe(true);
    save().click();
    expect(confirmed).not.toHaveBeenCalled();
    click('confirmSameParticipant');
    save().click();
    expect(confirmed).toHaveBeenCalledExactlyOnceWith({
      ...participant, email: corrected, expectedVersion: 7, confirmSameParticipant: true, resendInvitation: false,
    });
  });

  it('only requests a replacement by explicit choice and binds it to the reviewed version', () => {
    requestReplacement();
    save().click();
    expect(confirmed).toHaveBeenCalledExactlyOnceWith({
      ...participant, email: corrected, expectedVersion: 7, confirmSameParticipant: true, resendInvitation: true,
    });
  });

  it('updates both warning lines when switching language without losing the choice', () => {
    requestReplacement();
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('nl', {
      ref_tests: { detail: { edit_participant: { revoke: 'Oude toegang vervalt', queued: 'Planning blijft' } } },
    });
    translate.use('nl');
    fixture.detectChanges();
    const warning = root.querySelector('[role="alert"]');
    expect(warning?.textContent).toContain('Oude toegang vervalt');
    expect(warning?.textContent).toContain('Planning blijft');
    expect(field('confirmSameParticipant').checked).toBe(true);
    expect(field('resendInvitation').checked).toBe(true);
  });

  it('drops confirmation on name and address changes and starts afresh on reopening', () => {
    requestReplacement();
    edit('participantLastName', 'Changed');
    expect(field('confirmSameParticipant').checked).toBe(false);
    expect(save().disabled).toBe(true);
    click('confirmSameParticipant');
    edit('participantEmail', 'other@example.invalid');
    expect(field('confirmSameParticipant').checked).toBe(false);
    expect(field('resendInvitation').checked).toBe(false);
    click('confirmSameParticipant');
    click('resendInvitation');
    field('participantEmail').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(cancelled).toHaveBeenCalledOnce();
    fixture.componentRef.setInput('show', false);
    fixture.detectChanges();
    fixture.componentRef.setInput('show', true);
    fixture.detectChanges();
    expect(field('participantEmail').value).toBe(participant.email);
    edit('participantEmail', 'other@example.invalid');
    expect(field('confirmSameParticipant').checked).toBe(false);
    expect(field('resendInvitation').checked).toBe(false);
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('honors server confirmation for a locally equivalent address only in the originating dialog', () => {
    edit('participantEmail', participant.email.toUpperCase());
    const code = 'RECIPIENT_CONFIRMATION_REQUIRED';
    correctionFailure.set({ code, dialog: new IsolatedBannerManager() });
    fixture.detectChanges();
    expect(field('confirmSameParticipant')).toBeNull();
    correctionFailure.set({ code, dialog });
    fixture.detectChanges();
    expect(field('confirmSameParticipant').checked).toBe(false);
    expect(save().disabled).toBe(true);
    click('confirmSameParticipant');
    save().click();
    expect(confirmed).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ confirmSameParticipant: true }));
  });

  it.each(['undelivered', 'PENDING_APPROVAL', 'REJECTED', 'EXPIRED', 'unavailable', 'no grant'])(
    'allows a correction without offering a new request when %s', blocker => {
      if (blocker === 'unavailable') features.set([]);
      else if (blocker === 'no grant') permissions.set([ViewDetail, UpdateDetails]);
      else fixture.componentRef.setInput('initialData', {
        ...attempt, ...(blocker === 'undelivered' ? { invitationSent: false } : { status: blocker }),
      });
      fixture.detectChanges();
      edit('participantEmail', corrected);
      expect(field('resendInvitation')).toBeNull();
      expect(root.textContent).toContain('ref_tests.detail.edit_participant.queued');
      click('confirmSameParticipant');
      save().click();
      expect(confirmed).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ resendInvitation: false }));
    },
  );

  it.each([
    'RequestInvitations', 'DispatchInvitations', SendInvitations, 'deadline', 'RECIPIENT_INVITATION_UNAVAILABLE',
    'REFTEST_WINDOW_CLOSED', 'FEATURE_DISABLED', 'SETTINGS_UNAVAILABLE',
  ])('requires explicit deferral when a selected request loses eligibility through %s', blocker => {
    requestReplacement();
    if (blocker === 'RequestInvitations' || blocker === 'DispatchInvitations') {
      features.update(current => current.filter(key => key !== blocker));
    } else if (blocker === SendInvitations) permissions.set([ViewDetail, UpdateDetails]);
    else if (blocker === 'deadline') vi.setSystemTime(new Date(attempt.schedule.startBeforeUtc));
    else correctionFailure.set({ code: blocker, dialog });
    // The enabled control may still be on screen when eligibility changes.
    save().click();
    fixture.detectChanges();
    expect(confirmed).not.toHaveBeenCalled();
    expect(field('resendInvitation')).toBeNull();
    expect(save().disabled).toBe(true);
    click('saveWithoutInvitation');
    expect(confirmed).not.toHaveBeenCalled();
    save().click();
    expect(confirmed).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
      email: corrected, confirmSameParticipant: true, resendInvitation: false,
    }));
  });

  it('keeps a blocked send explicit while staff fix another typo', () => {
    requestReplacement();
    correctionFailure.set({ code: 'RECIPIENT_INVITATION_UNAVAILABLE', dialog });
    fixture.detectChanges();
    edit('participantEmail', 'another@example.invalid');
    click('confirmSameParticipant');
    expect(save().disabled).toBe(true);
    click('saveWithoutInvitation');
    save().click();
    expect(confirmed).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ resendInvitation: false }));
  });

  it('requires a new opt-in when mail resumes after a blocked address changed', () => {
    requestReplacement();
    features.set([]);
    fixture.detectChanges();
    edit('participantEmail', 'another@example.invalid');
    expect(root.querySelector('#saveWithoutInvitation')).not.toBeNull();
    features.set(['RequestInvitations', 'DispatchInvitations']);
    fixture.detectChanges();
    expect(field('resendInvitation').checked).toBe(false);
    expect(field('confirmSameParticipant').checked).toBe(false);
  });

  it('retains the request through capability verification without allowing a send while unresolved', () => {
    requestReplacement();
    status.set('loading');
    features.set([]);
    fixture.detectChanges();
    expect(save().disabled).toBe(true);
    save().click();
    expect(confirmed).not.toHaveBeenCalled();
    features.set(['RequestInvitations', 'DispatchInvitations']);
    status.set('ready');
    fixture.detectChanges();
    expect(field('confirmSameParticipant').checked).toBe(true);
    expect(field('resendInvitation').checked).toBe(true);
  });

  it('forgets a revoked send choice even while capabilities are still loading', () => {
    requestReplacement();
    status.set('loading');
    features.set([]);
    fixture.detectChanges();
    permissions.update(current => current.filter(grant => grant !== SendInvitations));
    fixture.detectChanges();
    expect(root.querySelector('#saveWithoutInvitation')).not.toBeNull();
    permissions.update(current => [...current, SendInvitations]);
    status.set('ready');
    features.set(['RequestInvitations', 'DispatchInvitations']);
    fixture.detectChanges();
    expect(field('confirmSameParticipant').checked).toBe(true);
    expect(field('resendInvitation').checked).toBe(false);
    expect(confirmed).not.toHaveBeenCalled();
  });

  it.each([ViewDetail, UpdateDetails])('rechecks %s on confirmation', lost => {
    requestReplacement();
    permissions.update(current => current.filter(grant => grant !== lost));
    save().click();
    fixture.detectChanges();
    expect(save().disabled).toBe(true);
    expect(cancelled).toHaveBeenCalledOnce();
    expect(field('participantEmail').value).toBe('');
    permissions.update(current => [...current, lost]);
    fixture.detectChanges();
    expect(field('participantEmail').value).toBe(participant.email);
    expect(field('resendInvitation')).toBeNull();
    expect(confirmed).not.toHaveBeenCalled();
  });

  it('blocks invalid and busy edits and preserves the draft after failure', () => {
    edit('participantEmail', 'invalid');
    field('participantEmail').dispatchEvent(new Event('blur'));
    fixture.detectChanges();
    expect(root.textContent).toContain('ref_tests.detail.edit_participant.email_invalid');
    expect(save().disabled).toBe(true);
    requestReplacement();
    fixture.componentRef.setInput('loading', true);
    fixture.detectChanges();
    expect(root.querySelector('[role="dialog"]')?.getAttribute('aria-busy')).toBe('true');
    expect(save().disabled).toBe(true);
    save().click();
    field('participantEmail').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(cancelled).not.toHaveBeenCalled();
    expect(confirmed).not.toHaveBeenCalled();
    fixture.componentRef.setInput('loading', false);
    dialog.error('Save failed', '', 0);
    fixture.detectChanges();
    expect(root.textContent).toContain('Save failed');
    expect(field('participantEmail').value).toBe(corrected);
    expect(field('resendInvitation').checked).toBe(true);
  });
});

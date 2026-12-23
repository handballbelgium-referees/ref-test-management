import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, expect, it, vi } from 'vitest';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { signal } from '@angular/core';
import { RefTestDetailData } from '../../../../../services/ref-test-detail-data';
import { UpdateDetailsDialog } from './update-details-dialog';

afterEach(() => {
  TestBed.resetTestingModule();
  document.body.style.overflow = '';
});

it('offers a replacement only after changing a previously invited address', () => {
  const ready = signal(true);
  const current = signal({
    id: 'test', editRevision: '1', firstName: 'Test', lastName: 'Fixture',
    status: 'PENDING', email: 'old@example.invalid', invitationSent: true,
  });
  TestBed.configureTestingModule({ providers: [provideTranslateService(), {
    provide: RefTestDetailData, useValue: { participantConcealed: () => false, participantAllowed: () => true, participantGrantChecking: () => false, refTestData: current, participantReady: ready, refreshing: () => false, refreshFailed: () => false },
  }] });
  const fixture = TestBed.createComponent(UpdateDetailsDialog);
  const component = fixture.componentRef;
  component.setInput('initialData', {
    id: 'test', editRevision: '1', firstName: 'Test', lastName: 'Fixture',
    status: 'PENDING', email: 'old@example.invalid', invitationSent: true,
  });
  component.setInput('bannerManager', new IsolatedBannerManager());
  component.setInput('show', true);
  component.setInput('loading', false);
  const emit = vi.fn();
  fixture.componentInstance['confirm'].subscribe(emit);
  fixture.detectChanges();
  const root: HTMLElement = fixture.nativeElement;
  expect(root.querySelector('input[type=checkbox]')).toBeNull();
  expect(root.textContent).not.toContain('edit_participant.new_acceptance');
  const email = root.querySelector<HTMLInputElement>('#participantEmail')!;
  email.value = 'new@example.invalid';
  email.dispatchEvent(new Event('input'));
  fixture.detectChanges();
  expect(root.textContent).toContain('edit_participant.new_acceptance');
  expect(root.textContent).toContain('edit_participant.legacy_review');
  root.querySelector<HTMLInputElement>('input[type=checkbox]')!.click();
  current.set({ ...current() });
  fixture.detectChanges();
  expect(email.value).toBe('new@example.invalid');
  expect(root.querySelector<HTMLInputElement>('input[type=checkbox]')!.checked).toBe(true);
  ready.set(false);
  fixture.componentInstance['onConfirm']();
  expect(emit).not.toHaveBeenCalled();
  ready.set(true);
  fixture.componentInstance['onConfirm']();
  expect(emit).toHaveBeenCalledWith(expect.objectContaining({
    email: 'new@example.invalid', resendInvitation: true, expectedRevision: '1',
  }));
  current.set({ ...current(), invitationSent: false });
  fixture.detectChanges();
  expect(root.querySelector('input[type=checkbox]')).toBeNull();
  expect(email.value).toBe('new@example.invalid');
  current.set({ ...current(), editRevision: '2' });
  fixture.componentInstance['onConfirm']();
  fixture.detectChanges();
  expect(root.textContent).toContain('edit_participant.conflict');
  expect(emit).toHaveBeenCalledTimes(1);
  current.set({ ...current(), editRevision: '1', firstName: 'Changed' });
  fixture.detectChanges();
  fixture.componentInstance['onConfirm']();
  expect(emit).toHaveBeenCalledTimes(1);
  expect(root.textContent).toContain('edit_participant.conflict');
});

it('hands focus to a stable field before retry and leaves deliberate movement alone', () => {
  const current = signal({ id: 'one', firstName: 'Test', lastName: 'User', email: 'test@example.invalid' });
  const refreshing = signal(false);
  const refreshFailed = signal(true);
  const refresh = vi.fn(() => {
    expect(document.activeElement?.id).toBe('participantFirstName');
    refreshing.set(true);
    refreshFailed.set(false);
  });
  TestBed.configureTestingModule({ providers: [provideTranslateService(), {
    provide: RefTestDetailData, useValue: { participantConcealed: () => false, participantAllowed: () => true, participantGrantChecking: () => false, refTestData: current, participantReady: () => !refreshFailed(), refreshing, refreshFailed, refresh },
  }] });
  const fixture = TestBed.createComponent(UpdateDetailsDialog);
  fixture.componentRef.setInput('initialData', current());
  fixture.componentRef.setInput('show', true);
  fixture.componentRef.setInput('loading', false);
  fixture.componentRef.setInput('bannerManager', new IsolatedBannerManager());
  fixture.detectChanges();
  const root: HTMLElement = fixture.nativeElement;
  const retry = root.querySelector<HTMLButtonElement>('[role=alert] button')!;
  retry.focus();
  retry.click();
  retry.click();
  expect(refresh).toHaveBeenCalledTimes(1);
  fixture.detectChanges();
  expect(root.querySelector('[role=status]')).toBeTruthy();
  const next = root.querySelector<HTMLInputElement>('#participantLastName')!;
  next.focus();
  refreshing.set(false);
  refreshFailed.set(true);
  fixture.detectChanges();
  expect(document.activeElement).toBe(next);
  root.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
  expect(refresh).toHaveBeenCalledTimes(2);
});

import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, expect, it, vi } from 'vitest';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { UpdateDetailsDialog } from './update-details-dialog';

afterEach(() => {
  TestBed.resetTestingModule();
  document.body.style.overflow = '';
});

it('offers a replacement only after changing a previously invited address', () => {
  TestBed.configureTestingModule({ providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(UpdateDetailsDialog);
  const component = fixture.componentRef;
  component.setInput('initialData', {
    id: 'test', firstName: 'Test', lastName: 'Fixture',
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
  fixture.componentInstance['onConfirm']();
  expect(emit).toHaveBeenCalledWith(expect.objectContaining({
    email: 'new@example.invalid', resendInvitation: true,
  }));
});

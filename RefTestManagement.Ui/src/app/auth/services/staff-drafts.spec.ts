import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { UpdateDetailsDialog } from '../../ref-tests/detail/components/ref-test-detail-tab/components/dialogs/update-details-dialog/update-details-dialog';
import { RefTestDetailOperationManager } from '../../ref-tests/detail/services/ref-test-detail-operation-manager';
import { IsolatedBannerManager } from '../../services/banner';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { Permissions } from '../models/permissions';
import { StaffSession } from './staff-session';

describe('Recipient correction across staff checks', () => {
  let http: HttpTestingController;
  let session: StaffSession;
  let fixture: ComponentFixture<UpdateDetailsDialog>;
  const submit = vi.fn();
  const confirm = () => fixture.componentInstance['onConfirm']();

  function respond() {
    http.expectOne('/Account/Session').flush({ version: 1, marker: 'A'.repeat(64) });
    http.expectOne('/Account/User').flush({ name: 'A', sub: 'staff' });
    const { ViewDetail, UpdateDetails, SendInvitations } = Permissions.RefTests;
    http.expectOne('/Account/Permissions').flush([ViewDetail, UpdateDetails, SendInvitations]);
  }

  beforeEach(async () => {
    vi.useFakeTimers();
    vi.stubGlobal('BroadcastChannel', undefined);
    submit.mockClear();
    TestBed.configureTestingModule({
      imports: [UpdateDetailsDialog],
      providers: [
        provideHttpClient(), provideHttpClientTesting(), provideTranslateService({ fallbackLang: 'en' }),
        { provide: FeatureCapabilities, useValue: { status: signal('ready'), has: () => true } },
        { provide: RefTestDetailOperationManager, useValue: { correctionFailure: signal(null) } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    session = TestBed.inject(StaffSession);
    respond();
    await vi.advanceTimersByTimeAsync(0);
    fixture = TestBed.createComponent(UpdateDetailsDialog);
    fixture.componentRef.setInput('initialData', {
      id: 'target', firstName: 'A', lastName: 'Fixture', email: 'before@example.invalid',
      status: 'PENDING', invitationSent: true, version: 7,
    });
    fixture.componentRef.setInput('show', true);
    fixture.componentRef.setInput('loading', false);
    fixture.componentRef.setInput('bannerManager', new IsolatedBannerManager());
    fixture.componentInstance['confirm'].subscribe(submit);
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const field = root.querySelector<HTMLInputElement>('#participantEmail')!;
    field.value = 'draft@example.invalid';
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    for (const id of ['confirmSameParticipant', 'resendInvitation']) {
      root.querySelector<HTMLInputElement>('#' + id)!.click();
      fixture.detectChanges();
    }
    expect(fixture.componentInstance['canSave']()).toBe(true);
  });

  afterEach(() => {
    http.verify();
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('keeps the reviewed version through an outage and never submits on return', async () => {
    const outage = session.verify();
    confirm();
    http.expectOne('/Account/Session').flush(null, { status: 503, statusText: 'Unavailable' });
    await outage;
    fixture.detectChanges();
    confirm();
    expect(submit).not.toHaveBeenCalled();
    const retry = session.verify();
    respond();
    await retry;
    fixture.detectChanges();
    expect(submit).not.toHaveBeenCalled();
    confirm();
    expect(submit).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
      email: 'draft@example.invalid', expectedVersion: 7, confirmSameParticipant: true, resendInvitation: true,
    }));
  });

  it('erases the address and both decisions before a delayed confirmation can run', async () => {
    const probe = session.verify();
    http.expectOne('/Account/Session').flush({ version: 1, marker: 'B'.repeat(64) });
    await probe;
    const component = fixture.componentInstance;
    expect(component['participantModel']()).toEqual({ firstName: '', lastName: '', id: '', email: '' });
    expect(component['confirmed']()).toBe(false);
    expect(component['replacement']()).toBe('none');
    confirm();
    fixture.detectChanges();
    confirm();
    expect(submit).not.toHaveBeenCalled();
  });
});

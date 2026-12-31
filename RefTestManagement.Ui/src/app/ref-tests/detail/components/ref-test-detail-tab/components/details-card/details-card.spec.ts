import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { of, throwError } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { GetRefTestEditabilityGQL } from '../../../../../../../../graphql/generated';
import { Permissions } from '../../../../../../auth/models/permissions';
import { PermissionsService } from '../../../../../../auth/services/permissions';
import { DetailsCard } from './details-card';

describe('DetailsCard participant editing', () => {
  const { ViewDetail, UpdateDetails, Reset, Revive } = Permissions.RefTests;
  const grants = signal<string[]>([]);
  const fetch = vi.fn();
  let fixture: ComponentFixture<DetailsCard>;

  function result(id: string, canEditParticipantDetails: boolean) {
    return of({ data: { refTest: { __typename: 'RefTest', id, canEditParticipantDetails } } });
  }

  function button(label: string): HTMLButtonElement | null {
    const root: HTMLElement = fixture.nativeElement;
    return root.querySelector(`button[aria-label="ref_tests.detail.${label}"]`);
  }

  function editButton() {
    return button('edit_participant.edit_button');
  }

  beforeEach(() => {
    grants.set([ViewDetail, UpdateDetails]);
    fetch.mockReset().mockReturnValue(result('standalone', true));
    TestBed.configureTestingModule({
      imports: [DetailsCard],
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: GetRefTestEditabilityGQL, useValue: { fetch } },
        {
          provide: PermissionsService,
          useValue: { hasPermission: (permission: string) => grants().includes(permission) },
        },
      ],
    });
    fixture = TestBed.createComponent(DetailsCard);
    fixture.componentRef.setInput('refTestId', 'standalone');
    fixture.componentRef.setInput('status', 'PENDING');
    fixture.componentRef.setInput('name', '');
    fixture.componentRef.setInput('email', '');
  });

  it('lets authorized staff open the editor for an editable standalone attempt', async () => {
    const edit = vi.fn();
    fixture.componentInstance['edit'].subscribe(edit);
    await fixture.whenStable();
    expect(fetch).toHaveBeenCalledWith({
      variables: { id: 'standalone' },
      fetchPolicy: 'no-cache',
    });
    editButton()?.click();
    expect(edit).toHaveBeenCalledOnce();
  });

  it('does not carry standalone editability into a linked pending attempt', async () => {
    await fixture.whenStable();
    expect(editButton()).not.toBeNull();
    fetch.mockReturnValue(result('linked', false));
    fixture.componentRef.setInput('refTestId', 'linked');
    await fixture.whenStable();
    expect(fetch).toHaveBeenLastCalledWith({ variables: { id: 'linked' }, fetchPolicy: 'no-cache' });
    expect(editButton()).toBeNull();
  });

  it('requests no protected field without both permissions and closes on revocation', async () => {
    grants.set([ViewDetail]);
    await fixture.whenStable();
    grants.set([UpdateDetails]);
    await fixture.whenStable();
    expect(fetch).not.toHaveBeenCalled();
    expect(editButton()).toBeNull();
    grants.set([ViewDetail, UpdateDetails]);
    await fixture.whenStable();
    expect(editButton()).not.toBeNull();
    const cancel = vi.fn();
    fixture.componentInstance['editUnavailable'].subscribe(cancel);
    grants.set([]);
    await fixture.whenStable();
    expect(editButton()).toBeNull();
    expect(cancel).toHaveBeenCalledOnce();
    expect(fetch).toHaveBeenCalledOnce();
  });

  it('fails closed on a failed check or a result for another attempt', async () => {
    fetch.mockReturnValueOnce(throwError(() => new Error('offline')));
    await fixture.whenStable();
    expect(editButton()).toBeNull();
    fixture.componentRef.setInput('refTestId', 'other');
    await fixture.whenStable();
    expect(editButton()).toBeNull();
  });

  it('keeps the existing reset and revive controls independent of editing', async () => {
    grants.set([ViewDetail, UpdateDetails, Reset, Revive]);
    fixture.componentRef.setInput('status', 'IN_PROGRESS');
    await fixture.whenStable();
    expect(button('reset.reset_button')).toBeNull();
    fixture.componentRef.setInput('canReset', true);
    await fixture.whenStable();
    expect(button('reset.reset_button')).not.toBeNull();
    fixture.componentRef.setInput('status', 'COMPLETED');
    await fixture.whenStable();
    expect(button('reset.reset_button')).not.toBeNull();
    fixture.componentRef.setInput('isAnonymized', true);
    fixture.componentRef.setInput('status', 'PENDING');
    await fixture.whenStable();
    expect(fetch).not.toHaveBeenCalled();
    fixture.componentRef.setInput('isAnonymized', false);
    fixture.componentRef.setInput('status', 'EXPIRED');
    fetch.mockReturnValue(result('standalone', false));
    await fixture.whenStable();
    expect(button('revive.revive_button')).toBeNull();
    fixture.componentRef.setInput('canRevive', true);
    await fixture.whenStable();
    expect(button('revive.revive_button')).not.toBeNull();
    expect(editButton()).toBeNull();
  });
});

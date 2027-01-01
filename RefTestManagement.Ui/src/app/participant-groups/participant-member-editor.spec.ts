import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { MemberEdit, ParticipantMemberEditor, validMemberEdit } from './participant-member-editor';

const group = { id: 'group', version: '2', count: 1, name: 'Team' };
const contact = { firstName: 'Test', lastName: 'Fixture', email: 'test@example.invalid' };
const member = { ...contact, id: 'member', version: '1',
  confirmedAtUtc: '2098-01-01T00:00:00Z', expiresAtUtc: '2099-01-01T00:00:00Z' };
const add: MemberEdit = { kind: 'member', action: 'add', group, member: null, contact,
  confirmDistinct: false, needsConfirmation: false, storageAuthorized: false };

function setup(edit: MemberEdit) {
  TestBed.configureTestingModule({ imports: [ParticipantMemberEditor], providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(ParticipantMemberEditor);
  const changed = vi.fn();
  fixture.componentInstance.changed.subscribe(changed);
  fixture.componentRef.setInput('edit', edit);
  fixture.detectChanges();
  return { changed, element: fixture.nativeElement as HTMLElement };
}

describe('ParticipantMemberEditor', () => {
  it('requires valid contacts, a fresh authorization, and a real change for corrections', () => {
    const approved = { ...add, storageAuthorized: true };
    expect(validMemberEdit(add)).toBe(false);
    expect(validMemberEdit(approved)).toBe(true);
    for (const email of ['', 'space here@example.invalid', 'a@@b'])
      expect(validMemberEdit({ ...approved, contact: { ...contact, email } })).toBe(false);
    const correction: MemberEdit = { ...approved, action: 'correct', member };
    expect(validMemberEdit(correction)).toBe(false);
    expect(validMemberEdit({ ...correction, contact: { ...contact, firstName: 'Changed' } })).toBe(true);
    expect(validMemberEdit({ ...approved, needsConfirmation: true })).toBe(false);
    expect(validMemberEdit({ ...approved, needsConfirmation: true, confirmDistinct: true })).toBe(true);
  });

  it('withdraws both decisions when an acknowledged address changes', () => {
    const { changed, element } = setup({ ...add, storageAuthorized: true, needsConfirmation: true, confirmDistinct: true });
    const input = element.querySelector<HTMLInputElement>('#group-email')!;
    expect(input.autocomplete).toBe('off');
    input.value = 'updated@example.invalid';
    input.dispatchEvent(new Event('input'));
    expect(changed).toHaveBeenCalledWith({ ...add, contact: { ...contact, email: input.value } });
    expect(element.textContent).toContain('participantGroups.privacyHelp');
  });

  it('allows only one explicit renewal or removal of the identified membership', () => {
    const renew: MemberEdit = { ...add, action: 'renew', member };
    const { changed, element } = setup(renew);
    expect(validMemberEdit(renew)).toBe(false);
    expect(validMemberEdit({ ...renew, storageAuthorized: true })).toBe(true);
    expect(element.querySelectorAll('input')).toHaveLength(1);
    expect(element.querySelector<HTMLInputElement>('#group-storage')!.checked).toBe(false);
    expect(changed).not.toHaveBeenCalled();
    expect(validMemberEdit({ ...renew, action: 'remove' })).toBe(true);
    expect(validMemberEdit({ ...renew, action: 'remove', member: null })).toBe(false);
  });
});

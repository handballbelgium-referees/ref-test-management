import { Component, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { RosterContact, validContactField, validParticipant } from '../ref-tests/create/roster/roster-validation';
import type { GroupItem, GroupMember } from './participant-group-data';

export interface MemberEdit {
  kind: 'member';
  action: 'add' | 'correct' | 'remove' | 'renew';
  group: GroupItem;
  member: GroupMember | null;
  contact: RosterContact;
  storageAuthorized: boolean;
  needsConfirmation: boolean;
  confirmDistinct: boolean;
}

export function validMemberEdit(edit: MemberEdit): boolean {
  const { action, contact, member } = edit;
  if (action === 'add' ? !!member : !member) return false;
  if (action === 'remove') return true;
  if (!edit.storageAuthorized) return false;
  if (action === 'renew') return true;
  if (!validParticipant(contact) || (edit.needsConfirmation && !edit.confirmDistinct)) return false;
  return !member || contact.firstName.trim() !== member.firstName ||
    contact.lastName.trim() !== member.lastName || contact.email.trim() !== member.email;
}

@Component({
  selector: 'app-participant-member-editor',
  templateUrl: './participant-member-editor.html',
  imports: [TranslatePipe],
})
export class ParticipantMemberEditor {
  readonly edit = input.required<MemberEdit>();
  readonly changed = output<MemberEdit>();
  protected readonly fields = [
    { field: 'firstName', label: 'ref_tests.detail.edit_participant.first_name' },
    { field: 'lastName', label: 'ref_tests.detail.edit_participant.last_name' },
    { field: 'email', label: 'ref_tests.detail.edit_participant.email' },
  ] as const;
  protected readonly validField = validContactField;

  protected change(field: keyof RosterContact, value: string): void {
    const edit = this.edit();
    // A previous decision never authorizes retaining new contact details.
    this.changed.emit({ ...edit, contact: { ...edit.contact, [field]: value },
      storageAuthorized: false, needsConfirmation: false, confirmDistinct: false });
  }

  protected attest(field: 'storageAuthorized' | 'confirmDistinct', checked: boolean): void {
    this.changed.emit({ ...this.edit(), [field]: checked });
  }
}

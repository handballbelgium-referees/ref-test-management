import { Component, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { validSessionText } from '../ref-tests/create/roster/roster-validation';
import type { GroupItem } from './participant-group-data';

export interface GroupEdit {
  kind: 'group';
  action: 'create' | 'rename' | 'retire';
  group: GroupItem | null;
  name: string;
}

export function validGroupName(name: string): boolean {
  return validSessionText(name) && name.normalize().trim().length <= 100 && !name.includes('@');
}

export function validGroupEdit(edit: GroupEdit): boolean {
  if (edit.action === 'retire') return !!edit.group;
  if (!validGroupName(edit.name)) return false;
  return edit.action === 'create' ? !edit.group :
    !!edit.group && edit.name.trim().normalize() !== edit.group.name;
}

@Component({
  selector: 'app-participant-group-editor',
  templateUrl: './participant-group-editor.html',
  imports: [TranslatePipe],
})
export class ParticipantGroupEditor {
  readonly edit = input.required<GroupEdit>();
  readonly changed = output<GroupEdit>();
  protected readonly validName = validGroupName;

  protected rename(name: string): void {
    this.changed.emit({ ...this.edit(), name });
  }
}

import { Component, input, output } from '@angular/core';
import { FieldTree, FormField } from '@angular/forms/signals';
import { TranslatePipe } from '@ngx-translate/core';
import type { RosterContact } from '../../roster/roster-validation';

@Component({
  selector: 'app-ref-test-user-list-item',
  imports: [TranslatePipe, FormField],
  templateUrl: './ref-test-user-list-item.html',
  host: {
    class: 'block',
  },
})
export class RefTestUserListItem {
  readonly userFormControl = input.required<FieldTree<RosterContact, number>>();
  readonly index = input.required<number>();
  readonly showRemove = input<boolean>(true);
  readonly idPrefix = input('');
  readonly errors = input<Partial<Record<keyof RosterContact, string>>>({});

  protected readonly remove = output<void>();

  protected fieldId(field: string): string {
    const prefix = this.idPrefix();
    return (prefix ? prefix + '-' : '') + field + '-' + this.index();
  }

  protected error(field: keyof RosterContact): string | undefined {
    const control = this.userFormControl()[field]();
    return this.errors()[field] ?? (control.touched() && control.invalid() ? control.errors()[0]?.message : undefined);
  }
}

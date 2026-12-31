import { Component, computed, effect, inject, input, output } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { TranslatePipe } from '@ngx-translate/core';
import { map } from 'rxjs';
import { GetRefTestEditabilityGQL, RefTestStatus } from '../../../../../../../../graphql/generated';
import { HasPermission } from '../../../../../../auth/directives/has-permission.directive';
import { Permissions } from '../../../../../../auth/models/permissions';
import { PermissionsService } from '../../../../../../auth/services/permissions';

@Component({
  selector: 'app-details-card',
  imports: [TranslatePipe, HasPermission],
  templateUrl: './details-card.html',
  host: { class: 'block' },
})
export class DetailsCard {
  private readonly _permissions = inject(PermissionsService);
  private readonly _editabilityQuery = inject(GetRefTestEditabilityGQL);

  readonly refTestId = input.required<string>();
  readonly name = input.required<string>();
  readonly email = input.required<string>();
  readonly status = input.required<RefTestStatus>();
  readonly isAnonymized = input<boolean>(false);
  readonly canReset = input(false);
  readonly canRevive = input(false);
  protected readonly Permissions = Permissions;

  protected readonly edit = output<void>();
  protected readonly editUnavailable = output<void>();
  protected readonly reset = output<void>();
  protected readonly revive = output<void>();

  // Keep the protected edit flag out of the ordinary read-only detail projection.
  private readonly _editability = rxResource({
    params: () => {
      if (
        this.isAnonymized() ||
        this.status() === 'IN_PROGRESS' ||
        this.status() === 'COMPLETED' ||
        !this._permissions.hasPermission(Permissions.RefTests.ViewDetail) ||
        !this._permissions.hasPermission(Permissions.RefTests.UpdateDetails)
      ) {
        return undefined;
      }
      return this.refTestId();
    },
    stream: ({ params: id }) =>
      this._editabilityQuery.fetch({ variables: { id }, fetchPolicy: 'no-cache' }).pipe(
        map(({ data, error }) => {
          const test = data?.refTest;
          return (
            !error &&
            test?.__typename === 'RefTest' &&
            test.id === id &&
            test.canEditParticipantDetails === true
          );
        }),
      ),
  });

  protected readonly canEdit = computed(
    () => this._editability.hasValue() && this._editability.value(),
  );

  constructor() {
    // Close an open editor if this attempt or the staff member's access changes.
    effect(() => {
      if (!this.canEdit()) this.editUnavailable.emit();
    });
  }
}

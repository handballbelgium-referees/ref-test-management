import { Component, inject, input, output } from '@angular/core';
import { Router } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { RefTestStatus } from '../../../../../../../graphql/generated';
import { LocalizedDate } from '../../../../../shared/pipes/localized-date';
import { RefTestNode } from '../../../services/types';
import { MailStatus } from '../../../../shared/mail-status/mail-status';

@Component({
  selector: 'app-ref-test-mobile-card',
  imports: [MailStatus, TranslatePipe, LocalizedDate],
  templateUrl: './ref-test-mobile-card.html',
  host: {
    '[class]': 'canNavigate() ? "block cursor-pointer" : "block cursor-default"',
    '(click)': 'onCardClick($event)',
  },
})
export class RefTestMobileCard {
  private readonly router = inject(Router);

  readonly refTest = input.required<RefTestNode>();
  readonly selected = input.required<boolean>();
  readonly visibleColumns = input.required<Set<string>>();
  readonly passingPercentage = input.required<number>();
  readonly showCheckboxes = input<boolean>(false);
  readonly canNavigate = input<boolean>(true);

  protected readonly toggleSelection = output<string>();

  protected isColumnVisible(column: string): boolean {
    return this.visibleColumns().has(column);
  }

  protected getStatusClass(status: RefTestStatus): string {
    switch (status) {
      case 'COMPLETED':
        return 'bg-success-100 text-success-800';
      case 'IN_PROGRESS':
        return 'bg-blue-100 text-blue-800';
      case 'EXPIRED':
        return 'bg-red-100 text-red-800';
      case 'PENDING_APPROVAL':
        return 'bg-orange-100 text-orange-800';
      case 'REJECTED':
        return 'bg-error-100 text-error-800';
      case 'PENDING':
      default:
        return 'bg-yellow-100 text-yellow-800';
    }
  }

  protected onToggleSelection(): void {
    this.toggleSelection.emit(this.refTest().id);
  }

  protected onCardClick(event: MouseEvent): void {
    if (!this.canNavigate()) return;
    // Don't navigate if clicking on checkbox
    const target = event.target as HTMLElement;
    if (
      target.tagName === 'INPUT' ||
      target.closest('input[type="checkbox"]') ||
      event.ctrlKey ||
      event.metaKey ||
      event.shiftKey
    ) {
      return;
    }

    this.router.navigate(['/ref-tests', this.refTest().id]);
  }
}

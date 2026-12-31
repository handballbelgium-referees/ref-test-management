import { Component, inject, input, output } from '@angular/core';
import { Router } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { RefTestStatus } from '../../../../../../../graphql/generated';
import { LocalizedDate } from '../../../../../shared/pipes/localized-date';
import { ScoringResult } from '../../../../../shared/scoring-result';
import { RefTestNode } from '../../../services/types';

@Component({
  selector: 'tr[app-ref-test-table-row]',
  imports: [TranslatePipe, LocalizedDate, ScoringResult],
  templateUrl: './ref-test-table-row.html',
  host: {
    '[class]':
      'canNavigate() ? "hover:bg-neutral-50 transition-colors cursor-pointer" : "hover:bg-neutral-50 transition-colors cursor-default"',
    '(click)': 'onRowClick($event)',
  },
})
export class RefTestTableRow {
  private readonly router = inject(Router);

  readonly refTest = input.required<RefTestNode>();
  readonly selected = input.required<boolean>();
  readonly visibleColumns = input.required<Set<string>>();
  readonly canViewResults = input(false);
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

  protected onRowClick(event: MouseEvent): void {
    if (!this.canNavigate()) return;
    // Don't navigate if clicking on checkbox or if it's a modifier click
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

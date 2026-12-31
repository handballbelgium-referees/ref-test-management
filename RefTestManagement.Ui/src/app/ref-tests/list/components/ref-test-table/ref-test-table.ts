import { Component, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { IRefTestFilter, SortField } from '../../services/types';
import { RefTestTableRow } from '../ref-test-display/ref-test-table-row/ref-test-table-row';
import type { RefTestDisplayItem, StatusDetails } from '../ref-test-display/ref-test-display';

/**
 * Desktop table view for ref tests with sortable headers.
 * Displays ref tests in a responsive table with column visibility support.
 */
@Component({
  selector: 'app-ref-test-table',
  imports: [TranslatePipe, RefTestTableRow],
  templateUrl: './ref-test-table.html',
  host: {
    class: 'block',
  },
})
export class RefTestTable {
  readonly refTests = input.required<readonly RefTestDisplayItem[]>();
  readonly statusDetails = input<StatusDetails | null>(null);
  /** Disable CSS hiding when the parent mounts only one layout and transfers focus. */
  readonly autoHide = input(true);
  readonly labelledBy = input<string | null>(null);
  readonly visibleColumns = input.required<Set<string>>();
  readonly filter = input<IRefTestFilter>();
  readonly canViewResults = input(false);
  readonly allSelected = input(false);
  readonly someSelected = input(false);
  readonly selectedIds = input<ReadonlySet<string>>(new Set());
  readonly showCheckboxes = input<boolean>(false);
  readonly canNavigate = input<boolean>(true);

  protected readonly toggleSelectAll = output<void>();
  protected readonly toggleSelection = output<string>();
  protected readonly sortColumn = output<SortField>();

  protected isColumnVisible(column: string): boolean {
    return this.visibleColumns().has(column);
  }

  protected getAriaSort(field: SortField): string | null {
    const filter = this.filter();
    if (filter?.sortField !== field) return null;
    return filter.sortDirection === 'ASC' ? 'ascending' : 'descending';
  }

  protected isSelected(id: string): boolean {
    return this.selectedIds().has(id);
  }
}

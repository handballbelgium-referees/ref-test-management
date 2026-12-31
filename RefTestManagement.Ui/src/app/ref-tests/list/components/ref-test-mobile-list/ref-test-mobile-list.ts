import { Component, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { RefTestMobileCard } from '../ref-test-display/ref-test-mobile-card/ref-test-mobile-card';
import type { RefTestDisplayItem, StatusDetails } from '../ref-test-display/ref-test-display';

/**
 * Mobile list view for ref tests with select all header.
 * Displays ref tests in a card-based layout optimized for mobile devices.
 */
@Component({
  selector: 'app-ref-test-mobile-list',
  imports: [TranslatePipe, RefTestMobileCard],
  templateUrl: './ref-test-mobile-list.html',
  host: {
    class: 'block',
  },
})
export class RefTestMobileList {
  readonly refTests = input.required<readonly RefTestDisplayItem[]>();
  readonly statusDetails = input<StatusDetails | null>(null);
  /** Disable CSS hiding when the parent mounts only one layout and transfers focus. */
  readonly autoHide = input(true);
  readonly labelledBy = input<string | null>(null);
  readonly visibleColumns = input.required<Set<string>>();
  readonly canViewResults = input(false);
  readonly allSelected = input(false);
  readonly someSelected = input(false);
  readonly selectedCount = input(0);
  readonly selectedIds = input<ReadonlySet<string>>(new Set());
  readonly showCheckboxes = input<boolean>(false);
  readonly canNavigate = input<boolean>(true);

  protected readonly toggleSelectAll = output<void>();
  protected readonly toggleSelection = output<string>();

  isSelected(id: string): boolean {
    return this.selectedIds().has(id);
  }
}

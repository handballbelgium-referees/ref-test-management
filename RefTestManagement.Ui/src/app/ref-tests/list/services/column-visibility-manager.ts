import { computed, effect, inject, Service, signal } from '@angular/core';
import { FeatureCapabilities } from '../../../services/feature-capabilities';
import { COLUMNS } from './constants';

/**
 * Service responsible for managing column visibility state for the ref test list table.
 * Handles which columns are shown/hidden and the column menu state.
 */
@Service()
export class ColumnVisibilityManager {
  // ========================================================================
  // STATE
  // ========================================================================

  private readonly features = inject(FeatureCapabilities);
  readonly customizable = computed(() => this.features.has('ColumnPreferences'));
  private readonly defaults = new Set<string>([
      COLUMNS.TITLE,
      COLUMNS.PARTICIPANT,
      COLUMNS.STATUS,
      COLUMNS.QUESTIONS,
      COLUMNS.MAX_TIME,
      COLUMNS.SCORE,
      COLUMNS.INVITATION,
      COLUMNS.RESULTS,
      COLUMNS.STARTED,
      COLUMNS.COMPLETED,
    ]);
  // An operator may temporarily hide customization. Never overwrite the staff member's choices.
  private readonly preferences = signal(new Set(this.defaults));
  readonly visibleColumns = computed(() => this.customizable() ? this.preferences() : this.defaults);

  /**
   * Whether the column visibility menu is shown
   */
  readonly showColumnMenu = signal(false);

  constructor() {
    effect(() => {
      if (!this.customizable()) this.showColumnMenu.set(false);
    });
  }

  // ========================================================================
  // COLUMN VISIBILITY OPERATIONS
  // ========================================================================

  /**
   * Check if a column is currently visible
   */
  isColumnVisible(column: string): boolean {
    return this.visibleColumns().has(column);
  }

  /**
   * Toggle visibility of a column
   */
  toggleColumn(column: string): void {
    if (!this.customizable()) return;
    this.preferences.update((cols) => {
      const newCols = new Set(cols);
      if (newCols.has(column)) {
        newCols.delete(column);
      } else {
        newCols.add(column);
      }
      return newCols;
    });
  }

  /**
   * Toggle the column visibility menu
   */
  toggleColumnMenu(): void {
    if (!this.customizable()) return;
    this.showColumnMenu.update((show) => !show);
  }

  /**
   * Show all columns
   */
  showAllColumns(): void {
    if (!this.customizable()) return;
    this.preferences.set(
      new Set([
        COLUMNS.TITLE,
        COLUMNS.PARTICIPANT,
        COLUMNS.STATUS,
        COLUMNS.QUESTIONS,
        COLUMNS.MAX_TIME,
        COLUMNS.SCORE,
        COLUMNS.INVITATION,
        COLUMNS.RESULTS,
        COLUMNS.STARTED,
        COLUMNS.COMPLETED,
        COLUMNS.SCHEDULED,
      ]),
    );
  }

  /**
   * Hide all columns except required ones (title and participant)
   */
  showMinimalColumns(): void {
    if (!this.customizable()) return;
    this.preferences.set(new Set([COLUMNS.TITLE, COLUMNS.PARTICIPANT]));
  }

  /**
   * Reset to default column visibility
   */
  resetToDefault(): void {
    this.showAllColumns();
  }
}

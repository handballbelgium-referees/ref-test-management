import {
  afterNextRender,
  Component,
  ElementRef,
  computed,
  DestroyRef,
  effect,
  ErrorHandler,
  inject,
  signal,
} from '@angular/core';
import { RefTestCacheUpdater } from '../services/ref-test-cache-updater';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { onlyCompleteData } from 'apollo-angular';
import { catchError, exhaustMap, map, of, startWith, Subject, tap } from 'rxjs';
import {
  GetScoreConfigurationGQL,
  RefTestStatus,
  SortEnumType,
} from '../../../../graphql/generated';
import { Permissions } from '../../auth/models/permissions';
import { PermissionsService } from '../../auth/services/permissions';
import { Banner } from '../../shared/components/banner/banner';
import { PullToRefresh } from '../../shared/components/pull-to-refresh/pull-to-refresh';
import { RefTestData } from '../services/ref-test-data';
import { ApproveRefTestsDialog } from './components/dialogs/approve-ref-tests-dialog/approve-ref-tests-dialog';
import { DeleteRefTestsDialog } from './components/dialogs/delete-ref-tests-dialog/delete-ref-tests-dialog';
import { GenerateReportDialog } from './components/dialogs/generate-report-dialog/generate-report-dialog';
import { RejectRefTestsDialog } from './components/dialogs/reject-ref-tests-dialog/reject-ref-tests-dialog';
import { ResetRefTestsDialog } from './components/dialogs/reset-ref-tests-dialog/reset-ref-tests-dialog';
import { ReviveRefTestsDialog } from './components/dialogs/revive-ref-tests-dialog/revive-ref-tests-dialog';
import { SendInvitationsDialog } from './components/dialogs/send-invitations-dialog/send-invitations-dialog';
import { SendResultsDialog } from './components/dialogs/send-results-dialog/send-results-dialog';
import { RefTestFiltersCard } from './components/filters/ref-test-filters-card/ref-test-filters-card';
import { RefTestActions } from './components/ref-test-actions/ref-test-actions';
import { RefTestEmptyState } from './components/ref-test-empty-state/ref-test-empty-state';
import { RefTestListHero } from './components/ref-test-list-hero/ref-test-list-hero';
import { RefTestListToolbar } from './components/ref-test-list-toolbar/ref-test-list-toolbar';
import { RefTestMobileList } from './components/ref-test-mobile-list/ref-test-mobile-list';
import { RefTestPagination } from './components/ref-test-pagination/ref-test-pagination';
import { RefTestPerformanceWarning } from './components/ref-test-performance-warning/ref-test-performance-warning';
import { RefTestTable } from './components/ref-test-table/ref-test-table';
import { ColumnVisibilityManager } from './services/column-visibility-manager';
import { COLUMNS, REF_TEST_CONFIG } from './services/constants';
import { RefTestFilterActions } from './services/ref-test-filter-actions';
import { RefTestFilterState } from './services/ref-test-filter-state';
import { RefTestLocalStateManager } from './services/ref-test-local-state-manager';
import { RefTestOperationManager } from './services/ref-test-operation-manager';
import { RefTestQueryBuilder } from './services/ref-test-query-builder';
import { RefTestSelectionManager } from './services/ref-test-selection-manager';
import { RefTestUIHelpers } from './services/ref-test-ui-helpers';
import { IResetOptions, RefTestNode, SortField } from './services/types';

/**
 * Main component for listing and managing reference tests.
 * Provides filtering, sorting, selection, and operations.
 */
@Component({
  selector: 'app-list-ref-tests',
  imports: [
    TranslatePipe,
    RefTestFiltersCard,
    RefTestActions,
    SendInvitationsDialog,
    SendResultsDialog,
    DeleteRefTestsDialog,
    GenerateReportDialog,
    ResetRefTestsDialog,
    ReviveRefTestsDialog,
    ApproveRefTestsDialog,
    RejectRefTestsDialog,
    PullToRefresh,
    RefTestListHero,
    RefTestListToolbar,
    RefTestEmptyState,
    RefTestTable,
    RefTestMobileList,
    RefTestPerformanceWarning,
    RefTestPagination,
    Banner,
  ],
  providers: [RefTestOperationManager],
  templateUrl: './list-ref-tests.html',
  host: {
    class: 'block',
  },
})
export class ListRefTests {
  // ========================================================================
  // DEPENDENCIES
  // ========================================================================
  private readonly _router = inject(Router);
  private readonly _route = inject(ActivatedRoute);
  private readonly _scoreConfigGQL = inject(GetScoreConfigurationGQL);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _errorHandler = inject(ErrorHandler);

  // Services
  protected readonly filterState = inject(RefTestFilterState);
  protected readonly filterActions = inject(RefTestFilterActions);
  protected readonly queryBuilder = inject(RefTestQueryBuilder);
  protected readonly dataService = inject(RefTestData);
  private readonly cacheUpdater = inject(RefTestCacheUpdater);
  private readonly retirement = this.cacheUpdater.retirement;
  protected readonly selectionManager = inject(RefTestSelectionManager);
  protected readonly operationManager = inject(RefTestOperationManager);
  protected readonly localStateManager = inject(RefTestLocalStateManager);
  protected readonly columnVisibility = inject(ColumnVisibilityManager);
  protected readonly uiHelpers = inject(RefTestUIHelpers);
  private readonly _permissions = inject(PermissionsService);

  // ========================================================================
  // CONSTANTS
  // ========================================================================
  protected readonly COLUMNS = COLUMNS;
  protected readonly REF_TEST_CONFIG = REF_TEST_CONFIG;

  // ========================================================================
  // UI STATE
  // ========================================================================
  protected readonly isRefreshing = signal(false);
  private readonly _fetchMoreRequests = new Subject<void>();
  protected readonly loadingMore = toSignal(
    this._fetchMoreRequests.pipe(
      exhaustMap(() =>
        this.dataService.fetchMore().pipe(
          tap((result) => {
            if (result.data?.refTests) {
              const baseIds = new Set(
                (this._queryData()?.edges ?? [])
                  .map((e) => e?.node?.id)
                  .filter((id): id is string => !!id),
              );

              const edges = result.data.refTests.edges ?? [];
              const newRefTests = edges
                .filter((edge): edge is NonNullable<typeof edge> => !!edge && !!edge.node)
                .map((edge) => edge.node as RefTestNode);

              const alreadyLoadedIds = new Set([
                ...baseIds,
                ...this.localStateManager.getAdditionalLoadedRefTests().map((t) => t.id),
              ]);
              const uniqueNew = newRefTests.filter((t) => this.retirement.visible(t) && !alreadyLoadedIds.has(t.id));

              if (uniqueNew.length > 0) {
                this.localStateManager.addLoadedRefTests(uniqueNew);
              }
            }
          }),
          map(() => false),
          startWith(true),
          catchError((error: unknown) => {
            this.loadMoreError.set(true);
            this._errorHandler.handleError(error);
            return of(false);
          }),
        ),
      ),
    ),
    { initialValue: false },
  );
  protected readonly loadMoreError = signal(false);

  /** True when the user has at least one bulk-action permission, making row selection meaningful. */
  protected readonly showCheckboxes = computed(
    () =>
      this._permissions.hasPermission(Permissions.RefTests.SendInvitations) ||
      this._permissions.hasPermission(Permissions.RefTests.SendResults) ||
      this._permissions.hasPermission(Permissions.RefTests.SendReport) ||
      this._permissions.hasPermission(Permissions.RefTests.Delete) ||
      this._permissions.hasPermission(Permissions.RefTests.Reset) ||
      this._permissions.hasPermission(Permissions.RefTests.Revive) ||
      this._permissions.hasPermission(Permissions.RefTests.Approve),
  );

  protected readonly canNavigate = computed(() =>
    this._permissions.hasPermission(Permissions.RefTests.ViewDetail),
  );

  // ========================================================================
  // SEARCH
  // ========================================================================
  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;

  // ========================================================================
  // COMPUTED VALUES - Configuration
  // ========================================================================

  protected readonly passingPercentage = toSignal(
    this._scoreConfigGQL.watch().valueChanges.pipe(
      onlyCompleteData(),
      map((result) => result.data.scoreConfiguration.passingPercentage),
    ),
    { initialValue: 0 },
  );

  // ========================================================================
  // COMPUTED VALUES - Data
  // ========================================================================

  // Base computed that reads from the Apollo query result
  // All other computeds should derive from this to avoid redundant signal reads
  private readonly _queryData = computed(() => {
    return this.dataService.queryResult()?.data?.refTests;
  });

  protected readonly refTests = computed((): RefTestNode[] => {
    return this.allLoadedRefTests();
  });

  protected readonly totalCount = computed(() => this._queryData()?.totalCount ?? 0);

  protected readonly loading = this.dataService.loading;
  protected readonly queryError = this.dataService.queryError;
  protected readonly statusCounts = this.dataService.statusCounts;
  protected readonly isFiltered = computed(() => {
    const filter = this.filterState.filter();
    return (
      filter.searchTerm.trim().length > 0 ||
      Object.values({
        status: filter.status,
        invitationSent: filter.invitationSent,
        resultsSent: filter.resultsSent,
        isAnonymized: filter.isAnonymized,
        titleValue: filter.titleValue,
        language: filter.language,
        minQuestionScore: filter.minQuestionScore,
        maxQuestionScore: filter.maxQuestionScore,
        minAnswerScore: filter.minAnswerScore,
        maxAnswerScore: filter.maxAnswerScore,
        percentageRange: filter.percentageRange,
        minQuestions: filter.minQuestions,
        maxQuestions: filter.maxQuestions,
        minMaxTimeInMinutes: filter.minMaxTimeInMinutes,
        maxMaxTimeInMinutes: filter.maxMaxTimeInMinutes,
        startedAfter: filter.startedAfter,
        startedBefore: filter.startedBefore,
        completedAfter: filter.completedAfter,
        completedBefore: filter.completedBefore,
        scheduledAfter: filter.scheduledAfter,
        scheduledBefore: filter.scheduledBefore,
      }).some((value) => value !== undefined && value !== '')
    );
  });

  // Only show main loading spinner on initial load, not during pagination
  protected readonly showMainLoading = computed(() => {
    return this.loading() && !this.loadingMore() && this.refTests().length === 0;
  });

  // ========================================================================
  // COMPUTED VALUES - Selection Summaries (delegated to selection manager)
  // ========================================================================

  protected readonly invitationSummary = this.selectionManager.createInvitationSummaryComputed(() =>
    this.allLoadedRefTests(),
  );

  protected readonly resultsSummary = this.selectionManager.createResultsSummaryComputed(() =>
    this.allLoadedRefTests(),
  );

  protected readonly refTestsToDelete = this.selectionManager.createRefTestsToDeleteComputed(() =>
    this.allLoadedRefTests(),
  );

  protected readonly reportSummary = this.selectionManager.createReportSummaryComputed(() =>
    this.allLoadedRefTests(),
  );

  protected readonly refTestsToReset = this.selectionManager.createRefTestsToResetComputed(() =>
    this.allLoadedRefTests(),
  );

  protected readonly refTestsToRevive = this.selectionManager.createRefTestsToReviveComputed(() =>
    this.allLoadedRefTests(),
  );

  protected readonly refTestsToApproveOrReject =
    this.selectionManager.createRefTestsToPendingApprovalComputed(() => this.allLoadedRefTests());

  // ========================================================================
  // COMPUTED VALUES - Selection State (delegated to selection manager)
  // ========================================================================

  protected readonly hasCompletedRefTestsSelected =
    this.selectionManager.createHasCompletedSelectedComputed(() => this.allLoadedRefTests());

  protected readonly hasPendingRefTestsSelected =
    this.selectionManager.createHasPendingSelectedComputed(() => this.allLoadedRefTests());

  protected readonly hasAnonymizedRefTestsSelected =
    this.selectionManager.createHasAnonymizedSelectedComputed(() => this.allLoadedRefTests());

  protected readonly hasInProgressOrCompletedRefTestsSelected = computed(() => {
    const selectedIds = this.selectionManager.selectedIds();
    const allRefTests = this.allLoadedRefTests();
    return Array.from(selectedIds).some((id) => {
      const refTest = allRefTests.find((rt) => rt.id === id);
      return refTest && (refTest.status === 'IN_PROGRESS' || refTest.status === 'COMPLETED');
    });
  });

  protected readonly hasExpiredRefTestsSelected = computed(() => {
    const selectedIds = this.selectionManager.selectedIds();
    const allRefTests = this.allLoadedRefTests();
    return Array.from(selectedIds).some((id) => {
      const refTest = allRefTests.find((rt) => rt.id === id);
      return refTest && refTest.status === 'EXPIRED';
    });
  });

  protected readonly hasApprovableRefTestsSelected =
    this.selectionManager.createHasApprovableSelectedComputed(() => this.allLoadedRefTests());

  protected readonly hasPendingApprovalRefTestsSelected =
    this.selectionManager.createHasPendingApprovalSelectedComputed(() => this.allLoadedRefTests());

  protected readonly allSelected = this.selectionManager.createAllSelectedComputed(
    () => this.refTests(),
    () => this.totalCount(),
  );

  protected readonly someSelected = this.selectionManager.createSomeSelectedComputed(
    () => this.refTests(),
    () => this.allSelected(),
  );

  protected readonly selectedCount = this.selectionManager.selectedCount;

  // ========================================================================
  // COMPUTED VALUES - Apollo Query Results
  // ========================================================================

  private readonly mergedRows = this.localStateManager.createApplyLocalStateComputed(
    () => {
      const queryData = this._queryData();
      if (!queryData) return [];

      const edges = queryData.edges ?? [];
      return edges
        .filter(
          (edge): edge is NonNullable<typeof edge> & { node: RefTestNode } => !!edge && !!edge.node,
        )
        .map((edge) => edge.node);
    },
  );

  // ========================================================================
  // LIFECYCLE
  // ========================================================================

  protected readonly allLoadedRefTests = computed(() =>
    this.mergedRows().filter(record => this.retirement.visible(record)),
  );

  constructor() {
    if (this._router.currentNavigation()?.extras.state?.['retired']) {
      const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
      afterNextRender(() => {
        if (host.ownerDocument.activeElement !== host.ownerDocument.body) return;
        const heading = host.querySelector('h1');
        if (heading) {
          heading.tabIndex = -1;
          heading.focus();
        }
      });
    }
    this.cacheUpdater.selectionInvalidated.pipe(takeUntilDestroyed()).subscribe(() => {
      // A bulk confirmation must never silently change its recipient set.
      for (const dialog of [
        this.operationManager.deleteDialog, this.operationManager.sendInvitationsDialog,
        this.operationManager.sendResultsDialog, this.operationManager.generateReportDialog,
        this.operationManager.resetDialog, this.operationManager.reviveDialog,
        this.operationManager.approveDialog, this.operationManager.rejectDialog,
      ]) dialog.cancel();
    });
    // Subscribe to real-time updates
    this.dataService.subscribeToRefTestUpdates(this._destroyRef);

    // Set callback for filter changes to reset pagination
    this.filterActions.setOnFilterChangeCallback(() => this.handleFilterChange());

    effect(() => {
      if (this.isRefreshing() && !this.loading()) {
        this.isRefreshing.set(false);
      }
    });

    // Read navigation state from history.state — reliable regardless of when the constructor runs
    const navState = history.state as { fromCreate?: boolean } | null;
    if (navState?.fromCreate) {
      // Clear the flag immediately to prevent re-triggering on manual page refresh
      window.history.replaceState({}, '', window.location.href);
      // Reset local UI state (pagination cursor, selection, etc.) and refetch.
      // The subscription is not reliable here: the SSE event fires during the mutation
      // while the list component doesn't exist yet, so it may be missed entirely.
      this.localStateManager.resetAllState();
      this.dataService.reset();
    }

    // Apply ?status query param (e.g. from the approval notification email link)
    // Only honour approval-specific statuses when the user actually has the approve permission.
    const statusParam = this._route.snapshot.queryParamMap.get('status') as RefTestStatus | null;
    const isApprovalStatus = statusParam === 'PENDING_APPROVAL' || statusParam === 'REJECTED';
    if (
      statusParam &&
      (!isApprovalStatus || this._permissions.hasPermission(Permissions.RefTests.Approve))
    ) {
      this.filterActions.setStatusFilter(statusParam);
      // Remove the param from the URL without re-navigating so back-button works cleanly
      void this._router.navigate([], {
        relativeTo: this._route,
        queryParams: { status: null },
        queryParamsHandling: 'merge',
        replaceUrl: true,
      });
    }
  }

  // ========================================================================
  // HELPER METHODS
  // ========================================================================

  private handleFilterChange(): void {
    this.loadMoreError.set(false);
    this.resetPagination();
  }

  private handleSearchChange(searchTerm: string): void {
    // Clear existing timer
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }

    // Set new timer
    this._searchDebounceTimer = setTimeout(() => {
      this.filterActions.setSearchTerm(searchTerm);
    }, REF_TEST_CONFIG.SEARCH_DEBOUNCE_MS);
  }

  // ========================================================================
  // LOAD MORE HANDLING
  // ========================================================================

  protected loadMore(): void {
    if (this.loadingMore() || !this.dataService.canLoadMore()) {
      return;
    }

    this.loadMoreError.set(false);
    this._fetchMoreRequests.next();
  }

  // ========================================================================
  // DATA OPERATIONS
  // ========================================================================

  protected refresh(): void {
    if (this.isRefreshing()) {
      return;
    }

    this.isRefreshing.set(true);
    this.resetPagination();
    this.dataService.reset();
  }

  protected retryQuery(): void {
    this.dataService.retry();
  }

  protected clearFilters(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this.filterState.reset();
    this.loadMoreError.set(false);
    this.resetPagination();
  }

  private resetPagination(): void {
    this.localStateManager.resetAllState();
  }

  // ========================================================================
  // FILTER METHODS (delegated to filter actions)
  // ========================================================================

  protected setStatusFilter(status?: RefTestStatus): void {
    this.filterActions.setStatusFilter(status);
  }

  protected setTitleFilter(titleId?: string): void {
    this.filterActions.setTitleFilter(titleId);
  }

  protected setInvitationFilter(invitationSent?: boolean): void {
    this.filterActions.setInvitationFilter(invitationSent);
  }

  protected setResultsFilter(resultsSent?: boolean): void {
    this.filterActions.setResultsFilter(resultsSent);
  }

  protected setIsAnonymizedFilter(isAnonymized?: boolean): void {
    this.filterActions.setIsAnonymizedFilter(isAnonymized);
  }

  protected setLanguageFilter(language?: string): void {
    this.filterActions.setLanguageFilter(language);
  }

  protected setSorting(sortField: SortField, sortDirection: SortEnumType): void {
    this.filterActions.setSorting(sortField, sortDirection);
  }

  protected setPerformanceFilters(performance: {
    minQuestionScore?: number;
    maxQuestionScore?: number;
    minAnswerScore?: number;
    maxAnswerScore?: number;
    percentageRange?: 'low' | 'medium' | 'high';
    minQuestions?: number;
    maxQuestions?: number;
    minMaxTimeInMinutes?: number;
    maxMaxTimeInMinutes?: number;
  }): void {
    this.filterActions.setPerformanceFilters(performance);
  }

  protected setDateRange(type: 'started' | 'completed' | 'scheduled', after?: string, before?: string): void {
    this.filterActions.setDateRange(type, after, before);
  }

  protected sortByColumn(field: SortField): void {
    this.filterActions.sortByColumn(field);
  }

  protected getAriaSort(field: SortField): 'none' | 'ascending' | 'descending' {
    return this.filterActions.getAriaSort(field);
  }

  protected onSearchInput(event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    this.handleSearchChange(value);
  }

  // ========================================================================
  // NAVIGATION
  // ========================================================================

  protected navigateToCreate(): void {
    void this._router.navigate(['/ref-tests/create']);
  }

  // ========================================================================
  // UI HELPERS (delegated to UI helpers service)
  // ========================================================================

  protected getStatusClass(status: RefTestStatus): string {
    return this.uiHelpers.getStatusClass(status);
  }

  // ========================================================================
  // SELECTION METHODS (delegated to selection manager)
  // ========================================================================

  protected toggleSelectAll(): void {
    this.selectionManager.toggleSelectAll(this.refTests());
  }

  protected toggleRefTestSelection(refTestId: string): void {
    this.selectionManager.toggleSelection(refTestId);
  }

  protected isSelected(refTestId: string): boolean {
    return this.selectionManager.isSelected(refTestId);
  }

  // ========================================================================
  // COLUMN VISIBILITY (delegated to column visibility manager)
  // ========================================================================

  protected isColumnVisible(column: string): boolean {
    return this.columnVisibility.isColumnVisible(column);
  }

  protected toggleColumn(column: string): void {
    this.columnVisibility.toggleColumn(column);
  }

  protected toggleColumnMenu(): void {
    this.columnVisibility.toggleColumnMenu();
  }

  // ========================================================================
  // DELETE OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmDelete(): void {
    this.operationManager.deleteDialog.confirm();
  }

  // ========================================================================
  // INVITATION OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmSendInvitations(): void {
    this.operationManager.sendInvitationsDialog.confirm(this.allLoadedRefTests());
  }

  // ========================================================================
  // RESULTS OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmSendResults(): void {
    this.operationManager.sendResultsDialog.confirm(this.allLoadedRefTests());
  }

  // ========================================================================
  // REPORT OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmGenerateReport(): void {
    this.operationManager.generateReportDialog.confirm();
  }

  // ========================================================================
  // RESET OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmReset(options: IResetOptions): void {
    this.operationManager.resetDialog.confirm(options);
  }

  // ========================================================================
  // REVIVE OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmRevive(): void {
    this.operationManager.reviveDialog.confirm();
  }

  // ========================================================================
  // APPROVE / REJECT OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmApprove(): void {
    this.operationManager.approveDialog.confirm();
  }

  protected confirmReject(reason: string): void {
    this.operationManager.rejectDialog.confirm(reason);
  }
}

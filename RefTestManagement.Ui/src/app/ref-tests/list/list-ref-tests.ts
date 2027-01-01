import {
  Component,
  computed,
  DestroyRef,
  effect,
  ErrorHandler,
  inject,
  signal,
  untracked,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { catchError, endWith, exhaustMap, map, of, startWith, Subject, tap } from 'rxjs';
import {
  RefTestStatus,
  SortEnumType,
} from '../../../../graphql/generated';
import { Permissions } from '../../auth/models/permissions';
import { Auth } from '../../auth/services/auth';
import { PermissionsService } from '../../auth/services/permissions';
import { FeatureCapabilities } from '../../services/feature-capabilities';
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
import { IResetOptions, RefTestNode, PerformanceFilter, SortField } from './services/types';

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
  host: { class: 'block' },
})
export class ListRefTests {
  // ========================================================================
  // DEPENDENCIES
  // ========================================================================
  private readonly _router = inject(Router);
  private readonly _route = inject(ActivatedRoute);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _errorHandler = inject(ErrorHandler);

  // Services
  protected readonly filterState = inject(RefTestFilterState);
  protected readonly filterActions = inject(RefTestFilterActions);
  protected readonly queryBuilder = inject(RefTestQueryBuilder);
  protected readonly dataService = inject(RefTestData);
  protected readonly selectionManager = inject(RefTestSelectionManager);
  protected readonly operationManager = inject(RefTestOperationManager);
  protected readonly localStateManager = inject(RefTestLocalStateManager);
  protected readonly columnVisibility = inject(ColumnVisibilityManager);
  protected readonly uiHelpers = inject(RefTestUIHelpers);
  private readonly _permissions = inject(PermissionsService);
  protected readonly features = inject(FeatureCapabilities);
  protected readonly canCreate = computed(() => this._permissions.hasPermission(Permissions.RefTests.Create) &&
    this.features.has('CreateStandalone') &&
    (this._permissions.hasPermission(Permissions.RefTests.Approve) || this.features.has('SubmitForApproval')));
  protected readonly canSuggestTitles = computed(() => this._permissions.hasPermission(Permissions.RefTests.ViewTitles) &&
    !this.dataService.accessLost() && this.features.has('SuggestTitles'));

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
            if (result.data?.refTests && this._queryData() && !this.dataService.accessLost()) {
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
              const uniqueNew = newRefTests.filter((t) => !alreadyLoadedIds.has(t.id));

              if (uniqueNew.length > 0) {
                this.localStateManager.addLoadedRefTests(uniqueNew);
              }
            }
          }),
          endWith(undefined),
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

  protected readonly showCheckboxes = this.operationManager.canSelect;

  protected readonly canNavigate = computed(() =>
    this._permissions.hasPermission(Permissions.RefTests.ViewDetail),
  );

  // ========================================================================
  // SEARCH
  // ========================================================================
  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;

  protected readonly canViewResults = this.dataService.canViewResults;
  // Confirmation distinguishes a first send from a resend using the protected resultsSent field.
  protected readonly canSendResults = computed(() => this.operationManager.allowed().results);
  protected readonly missingResultAccess = computed(() => !this.canViewResults() &&
    this._permissions.hasPermission(Permissions.RefTests.SendResults) && this.hasCompletedRefTestsSelected());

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

  protected readonly refTestsToApproveOrReject = computed(() => {
    const selected = this.selectionManager.selectedIds();
    return this.allLoadedRefTests()
      .filter((test) => selected.has(test.id) &&
        (test.status === 'PENDING_APPROVAL' || test.status === 'REJECTED'))
      .map(({ id, name, email, scheduledAt, schedule }) => ({ id, name, email, scheduledAt, schedule }));
  });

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

  private readonly _loadedRows = this.localStateManager.createApplyLocalStateComputed(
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
  protected readonly allLoadedRefTests = computed(() => this._queryData() ? this._loadedRows() : []);

  // ========================================================================
  // LIFECYCLE
  // ========================================================================

  constructor() {
    const session = inject(Auth).session;
    if (session) {
      this._destroyRef.onDestroy(session.onSuspend(() => {
        this.cancelSearch();
        this.isRefreshing.set(false);
        this.loadMoreError.set(false);
      }));
      this._destroyRef.onDestroy(session.onRetire(() => {
        this._fetchMoreRequests.complete();
        this.filterActions.setOnFilterChangeCallback(() => {});
      }));
    }
    this.operationManager.bindRows(this.allLoadedRefTests);
    // Subscribe to real-time updates
    this.dataService.subscribeToRefTestUpdates(this._destroyRef);

    // Paged rows live outside Apollo. Clear them when a new set of results replaces the current one.
    effect(() => {
      if (!this._queryData()) untracked(() => this.resetPagination());
    });
    effect(() => {
      const allowed = this.canViewResults();
      untracked(() => {
        this.resetPagination();
        if (!allowed) this.filterState.clearResultFilters();
      });
    });

    effect(() => {
      if (this.dataService.accessLost() || this.queryError() && !this._queryData()) {
        this.selectionManager.clearSelection();
        this.localStateManager.resetAllState();
        this.operationManager.cancelDialogs();
      } else if (!this.loading() && !this.queryError()) {
        this.operationManager.reconcileSelection(this.allLoadedRefTests());
      }
    });

    effect(() => {
      if (this.selectedCount() && (!this.showCheckboxes() ||
          (this.selectedCount() > 1 && !this.operationManager.canSelectMany()))) {
        this.selectionManager.clearSelection();
        this.operationManager.cancelDialogs();
      }
    });
    this._destroyRef.onDestroy(() => {
      this.cancelSearch();
      this.filterActions.setOnFilterChangeCallback(() => {});
      this.localStateManager.resetAllState();
      this.selectionManager.clearSelection();
    });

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

  private cancelSearch(): void {
    if (this._searchDebounceTimer !== null) clearTimeout(this._searchDebounceTimer);
    this._searchDebounceTimer = null;
  }

  private handleSearchChange(searchTerm: string): void {
    this.cancelSearch();
    this._searchDebounceTimer = setTimeout(() => {
      this._searchDebounceTimer = null;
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
    this.cancelSearch();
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
    if (titleId && !this.canSuggestTitles()) return;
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

  protected setPerformanceFilters(performance: PerformanceFilter): void {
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
    if (!this.canCreate()) return;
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
    if (!this.showCheckboxes() || (!this.operationManager.canSelectMany() && this.refTests().length > 1)) return;
    this.selectionManager.toggleSelectAll(this.refTests());
  }

  protected toggleRefTestSelection(refTestId: string): void {
    if (!this.showCheckboxes() || !this.refTests().some(test => test.id === refTestId)) return;
    if (!this.operationManager.canSelectMany() && !this.selectionManager.isSelected(refTestId)) {
      this.selectionManager.clearSelection();
    }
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
    if (!this.canSendResults()) return;
    this.operationManager.sendResultsDialog.confirm(this.allLoadedRefTests());
  }

  // ========================================================================
  // REPORT OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmGenerateReport(): void {
    if (!this._permissions.hasPermission(Permissions.RefTests.SendReport)) return;
    this.operationManager.generateReportDialog.confirm();
  }

  // ========================================================================
  // RESET OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmReset(options: IResetOptions): void {
    if (!this._permissions.hasPermission(Permissions.RefTests.Reset)) return;
    this.operationManager.resetDialog.confirm({ ...options, ids: this.refTestsToReset().map(row => row.id) });
  }

  // ========================================================================
  // REVIVE OPERATIONS (delegated to operation manager)
  // ========================================================================

  protected confirmRevive(): void {
    if (!this._permissions.hasPermission(Permissions.RefTests.Revive)) return;
    this.operationManager.reviveDialog.confirm(this.refTestsToRevive().map(row => row.id));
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

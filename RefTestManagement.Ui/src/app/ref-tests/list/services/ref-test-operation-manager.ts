import { computed, DestroyRef, effect, inject, Service, Signal, signal, untracked, WritableSignal } from '@angular/core';
import { TranslateService } from '@ngx-translate/core';
import { Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { Banner, IsolatedBannerManager } from '../../../services/banner';
import { FeatureCapabilities, ReportFormat } from '../../../services/feature-capabilities';
import { createDialogOperation, DialogOperationCallback } from '../../../shared/utils/dialog-utils';
import { featureErrorKey, refTestAccessDenied, RefTestData } from '../../services/ref-test-data';
import { RefTestLocalStateManager } from './ref-test-local-state-manager';
import { RefTestSelectionManager } from './ref-test-selection-manager';
import { IResetOptions, RefTestNode, ResultEmailRequest } from './types';

type ListAction = 'invitations' | 'results' | 'report' | 'delete' | 'reset' | 'revive' | 'approve' | 'reject';

/**
 * Service responsible for managing operations on ref tests
 * (delete, send invitations, send results, generate report, reset, revive)
 */
@Service({ autoProvided: false })
export class RefTestOperationManager {
  private readonly _bannerService = inject(Banner);
  private readonly _translateService = inject(TranslateService);
  private readonly _dataService = inject(RefTestData);
  private readonly _selectionManager = inject(RefTestSelectionManager);
  private readonly _localStateManager = inject(RefTestLocalStateManager);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  private readonly resultRequest = new ResultEmailRequest();
  private readonly rows = signal<Signal<RefTestNode[]> | undefined>(undefined);
  private readonly selectedRows = computed(() => {
    const ids = this._selectionManager.selectedIds();
    return this.rows()?.().filter(row => ids.has(row.id)) ?? [];
  });
  private readonly reviewedFormats = signal<readonly ReportFormat[]>([]);
  readonly reportFormats = this.reviewedFormats.asReadonly();

  constructor() {
    const session = inject(Auth).session;
    if (!session) return;
    this._destroyRef.onDestroy(session.onSuspend(() => {
      // Interrupted mutations deliberately suppress their normal completion callbacks.
      for (const ids of [this._deletingRefTestIds, this._sendingInvitationIds, this._sendingResultsIds,
        this._resettingRefTestIds, this._revivingRefTestIds, this._approvingRefTestIds, this._rejectingRefTestIds]) {
        ids.set(new Set());
      }
    }));
    this._destroyRef.onDestroy(session.onRetire(() => {
      this.cancelDialogs();
      this.reviewedFormats.set([]);
      this.resultRequest.clear();
      this.rows.set(undefined);
    }));
  }

  /** Include locally paged rows when rechecking the exact targets reviewed by the organizer. */
  bindRows(source: Signal<RefTestNode[]>): void {
    this.rows.set(source);
  }

  readonly resetChoices = computed(() => {
    const delivered = this.selectedRows().some(row => row.invitationSent &&
      (row.status === 'IN_PROGRESS' || row.status === 'COMPLETED'));
    const delivery = !delivered || this.features.has('DispatchInvitations');
    return {
      soft: this.features.has('SoftReset'),
      hard: this.features.has('HardReset') && delivery,
      rotate: this.features.has('RotateLink') && delivery && (!delivered || this.features.has('RequestInvitations')),
    };
  });

  readonly invitationsPaused = computed(() => !this.features.has('DispatchInvitations') && (
    this.features.has('RequestInvitations') && this.permissions.hasPermission(Permissions.RefTests.SendInvitations) ||
    this.selectedRows().some(row => row.invitationSent && (
      row.status === 'EXPIRED' && this.features.has('Revive') ||
      (row.status === 'COMPLETED' || row.status === 'IN_PROGRESS') && this.features.has('HardReset')
    ))
  ));

  /** The report selection is independent of permission to mutate several attempts at once. */
  private readonly actions = computed(() => {
    const may = (permission: string) => !this._dataService.accessLost() && this.permissions.hasPermission(permission);
    const grants = Permissions.RefTests;
    const dispatch = this.features.has('DispatchInvitations');
    return {
      invitations: may(grants.SendInvitations) && this.features.has('RequestInvitations') && dispatch,
      results: may(grants.SendResults) && this._dataService.canViewResults() && this.features.has('RequestResults'),
      report: may(grants.SendReport) && this.features.has('RequestReports') && this.features.reportFormats().length > 0,
      delete: may(grants.Delete) && this.features.has('DeleteTests'),
      reset: may(grants.Reset) && (this.features.has('SoftReset') || this.features.has('HardReset')),
      revive: may(grants.Revive) && this.features.has('Revive'),
      approve: may(grants.Approve),
      reject: may(grants.Approve),
    };
  });
  readonly bulk = computed(() => this.features.has('BulkActions'));
  readonly canSelectMany = computed(() => this.bulk() || this.actions().report);
  readonly canSelect = computed(() => Object.values(this.actions()).some(Boolean));
  readonly allowed = computed(() => {
    const count = this._selectionManager.selectedCount();
    const batch = count === 1 || count > 1 && this.bulk();
    const actions = this.actions();
    const reviveDelivery = this.features.has('DispatchInvitations') ||
      !this.selectedRows().some(row => row.status === 'EXPIRED' && row.invitationSent);
    return {
      invitations: batch && actions.invitations,
      results: batch && actions.results,
      report: count > 1 && actions.report,
      delete: batch && actions.delete,
      reset: batch && actions.reset && (this.resetChoices().soft || this.resetChoices().hard),
      revive: batch && actions.revive && reviveDelivery,
      approve: batch && actions.approve,
      reject: batch && actions.reject,
    };
  });

  private guardedDialog<T = void>(action: ListAction, callback: DialogOperationCallback<T>) {
    const dialog = createDialogOperation<T, string>(callback, this.getSelectedIds);
    // Keep only identifiers and eligibility, never names or addresses. A changed target needs a new review.
    const signature = () => JSON.stringify([
      this.getSelectedIds(),
      this.selectedRows().map(row => [row.id, row.status, row.isAnonymized, row.invitationSent, row.resultsSent]),
      action === 'reset' ? this.resetChoices() : null,
    ]);
    const current = () => {
      const selected = this.selectedRows();
      return this.allowed()[action] && (!this.rows() || selected.length === this._selectionManager.selectedCount()) &&
        (action === 'delete' || !selected.some(row => row.isAnonymized));
    };
    const stillAllowed = () => {
      if (!dialog.show()) return false;
      const changed = action === 'report' && this.allowed().report &&
        this.reportFormats().join() !== this.features.reportFormats().join();
      if (!changed && current() && dialog.initialData() === signature()) return true;
      untracked(() => {
        dialog.cancel();
        if (changed) this._bannerService.error(this._translateService.instant('featureAccess.reportChanged'));
      });
      return false;
    };
    effect(() => { stillAllowed(); });
    return {
      ...dialog,
      initiate: () => {
        if (!current() || !this._selectionManager.selectedCount()) return;
        if (action === 'report') this.reviewedFormats.set([...this.features.reportFormats()]);
        dialog.initiate(signature());
      },
      confirm: (params: T) => {
        if (this.rows() && stillAllowed()) dialog.confirm(params);
      },
    };
  }

  // ========================================================================
  // OPERATION STATE
  // ========================================================================
  private readonly _deletingRefTestIds = signal<Set<string>>(new Set());
  private readonly _sendingInvitationIds = signal<Set<string>>(new Set());
  private readonly _sendingResultsIds = signal<Set<string>>(new Set());
  private readonly _resettingRefTestIds = signal<Set<string>>(new Set());
  private readonly _revivingRefTestIds = signal<Set<string>>(new Set());
  private readonly _approvingRefTestIds = signal<Set<string>>(new Set());
  private readonly _rejectingRefTestIds = signal<Set<string>>(new Set());

  // ========================================================================
  // HELPER METHODS
  // ========================================================================
  private updateIds(target: WritableSignal<Set<string>>, ids: string[], add = true) {
    target.update((current) => {
      const next = new Set(current);
      ids.forEach((id) => (add ? next.add(id) : next.delete(id)));
      return next;
    });
  }
  private addIds(target: WritableSignal<Set<string>>, ids: string[]): void {
    this.updateIds(target, ids, true);
  }
  private removeIds(target: WritableSignal<Set<string>>, ids: string[]): void {
    this.updateIds(target, ids, false);
  }

  private getSelectedIds = () => Array.from(this._selectionManager.selectedIds());

  /** Do not confirm an operation against a selection the refreshed page no longer shows. */
  reconcileSelection(rows: readonly RefTestNode[]): void {
    const selected = this._selectionManager.selectedIds();
    if (!selected.size) return;
    const visible = new Set(rows.filter(row => selected.has(row.id)).map(row => row.id));
    if (visible.size === selected.size) return;
    this._selectionManager.selectedIds.set(visible);
    this.cancelDialogs();
  }

  cancelDialogs(): void {
    for (const dialog of [this.deleteDialog, this.sendInvitationsDialog, this.sendResultsDialog,
      this.generateReportDialog, this.resetDialog, this.reviveDialog, this.approveDialog, this.rejectDialog]) {
      dialog.cancel();
      dialog.bannerManager().clear?.();
    }
  }

  private showBatchFailure(message: string, count: number, errorCode?: string): void {
    // The mutation can partially succeed and close the modal. Keep recovery advice visible.
    let advice = 'scheduleApproval.retry';
    switch (errorCode) {
      case 'FEATURE_DISABLED':
      case 'SETTINGS_UNAVAILABLE':
        advice = 'featureAccess.unavailable';
        break;
      case 'REFTEST_WINDOW_CLOSED':
        advice = message === 'ref_tests.list.approve_partial_error' ? 'scheduleApproval.closed' : 'scheduleApproval.retake';
        break;
      case 'REFTEST_ALREADY_PUBLISHED': advice = 'publicationWarnings.published'; break;
      case 'REFTEST_REOPEN_SINGLE':
      case 'REFTEST_REOPEN_REQUIRED': advice = 'publicationWarnings.single'; break;
      case 'REFTEST_RESULT_HELD': advice = 'publicationWarnings.resultHeld'; break;
      case 'REFTEST_SCHEDULE_STALE': advice = 'scheduleEdit.stale'; break;
      case 'REFTEST_FORBIDDEN':
        this.permissions.refresh();
        advice = 'examDetail.denied';
        break;
    }
    this._bannerService.error(
      this._translateService.instant(message, { count }),
      this._translateService.instant(advice),
    );
    this._dataService.refreshSchedules();
  }

  private commandFailed(error: unknown, manager: IsolatedBannerManager | undefined, fallback: string): void {
    const key = featureErrorKey(error);
    if (key) {
      this.cancelDialogs();
      this._bannerService.error(this._translateService.instant(key));
      return;
    }
    if (refTestAccessDenied(error)) {
      this.resultRequest.clear();
      this.cancelDialogs();
      this.permissions.refresh();
      this._dataService.refreshSchedules();
      this._bannerService.error(this._translateService.instant('examDetail.denied'));
      return;
    }
    manager?.error(this._translateService.instant(fallback));
  }

  // ========================================================================
  // DIALOG OPERATIONS
  // ========================================================================

  readonly deleteDialog = this.guardedDialog('delete', (ids, _, bannerManager) => {
    this.addIds(this._deletingRefTestIds, ids);
    return this._dataService.deleteRefTests(ids, this._destroyRef, {
      onSuccess: (deletedIds) => {
        this._localStateManager.markAsDeleted(deletedIds);
        this._selectionManager.clearSelection();
        this._bannerService.success(
          this._translateService.instant('ref_tests.list.delete_success'),
        );
      },
      onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.delete_error'),
      onComplete: () => this.removeIds(this._deletingRefTestIds, ids),
    });
  });

  readonly sendInvitationsDialog = this.guardedDialog<RefTestNode[]>('invitations',
    (ids, allRefTests, bannerManager) => {
      const filtered = ids.filter(
        (id) => allRefTests.find((t) => t.id === id)?.status === 'PENDING',
      );
      if (!filtered.length) return;
      this.addIds(this._sendingInvitationIds, filtered);
      return this._dataService.sendInvitations(filtered, this._destroyRef, {
        onSuccess: (sendIds) => {
          this._localStateManager.markInvitationsSent(sendIds);
          this._selectionManager.clearSelection();
          if (sendIds.length !== filtered.length) {
            this._bannerService.error(this._translateService.instant('scheduleApproval.invite'));
            this._dataService.refreshSchedules();
            return;
          }
          this._bannerService.success(
            this._translateService.instant('ref_tests.list.invitations_sent'),
          );
        },
        onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.invitations_error'),
        onComplete: () => this.removeIds(this._sendingInvitationIds, filtered),
      });
    },
  );

  readonly sendResultsDialog = this.guardedDialog<RefTestNode[]>('results',
    (ids, allRefTests, bannerManager) => {
      const filtered = ids.filter(
        (id) => allRefTests.find((t) => t.id === id)?.status === 'COMPLETED',
      );
      if (!filtered.length) return;
      this.addIds(this._sendingResultsIds, filtered);
      return this._dataService.sendResults(filtered, this._destroyRef, {
        onSuccess: ({ successCount, failedCount, failedIds, errorCode }) => {
          this.resultRequest.clear();
          if (successCount) {
            this._selectionManager.selectedIds.set(new Set(failedIds));
            this._bannerService.success(
              this._translateService.instant('publicationWarnings.queued', { count: successCount }),
            );
          }
          if (failedCount) this.showBatchFailure('publicationWarnings.notQueued', failedCount, errorCode);
        },
        onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.results_error'),
        onComplete: () => this.removeIds(this._sendingResultsIds, filtered),
      }, this.resultRequest.idFor(filtered));
    },
  );

  readonly generateReportDialog = this.guardedDialog('report', (ids, _, bannerManager) => {
    return this._dataService.generateReport(ids, this._destroyRef, {
      onSuccess: (result) => {
        if (result.success) {
          this._selectionManager.clearSelection();
          this._bannerService.success(
            this._translateService.instant('publicationWarnings.reportQueued'),
            this._translateService.instant('ref_tests.list.report.ref_test_count', {
              count: result.refTestCount,
            }),
          );
        } else {
          const held = result.errorCode === 'REFTEST_REPORT_HELD';
          this._bannerService.error(this._translateService.instant(
            held ? 'publicationWarnings.reportHeld' : featureErrorKey(result) ?? 'ref_tests.list.report_error',
          ));
          if (held) this._dataService.refreshSchedules();
        }
      },
      onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.report_error'),
    }, this.reportFormats());
  });

  readonly resetDialog = this.guardedDialog<IResetOptions & { ids: string[] }>('reset', (selected, options, bannerManager) => {
    const ids = options.ids;
    const modes = this.resetChoices();
    if (!ids.length || ids.some(id => !selected.includes(id)) ||
      (options.resetType === 'HARD' ? !modes.hard : !modes.soft || options.regenerateToken && !modes.rotate)) return;
    this.addIds(this._resettingRefTestIds, ids);
    return this._dataService.resetRefTests(
      { ids, resetType: options.resetType, regenerateToken: options.regenerateToken },
      this._destroyRef,
      {
        onSuccess: ({ successCount, failedCount, failedIds, errorCode }) => {
          if (successCount > 0) {
            this._selectionManager.selectedIds.set(new Set(failedIds));
            this._bannerService.success(
              this._translateService.instant('ref_tests.list.reset_success', {
                count: successCount,
              }),
            );
          }
          if (failedCount > 0) {
            this.showBatchFailure('ref_tests.list.reset_partial_error', failedCount, errorCode);
          }
        },
        onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.reset_error'),
        onComplete: () => this.removeIds(this._resettingRefTestIds, ids),
      },
    );
  });

  readonly reviveDialog = this.guardedDialog<string[]>('revive', (selected, ids, bannerManager) => {
    if (!ids.length || ids.some(id => !selected.includes(id))) return;
    this.addIds(this._revivingRefTestIds, ids);
    return this._dataService.reviveRefTests(ids, this._destroyRef, {
      onSuccess: ({ successCount, failedCount, failedIds, errorCode }) => {
        if (successCount > 0) {
          this._selectionManager.selectedIds.set(new Set(failedIds));
          this._bannerService.success(
            this._translateService.instant('ref_tests.list.revive_success', {
              count: successCount,
            }),
          );
        }
        if (failedCount > 0) {
          this.showBatchFailure('ref_tests.list.revive_partial_error', failedCount, errorCode);
        }
      },
      onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.revive_error'),
      onComplete: () => this.removeIds(this._revivingRefTestIds, ids),
    });
  });

  readonly approveDialog = this.guardedDialog('approve', (ids, _, bannerManager) => {
    this.addIds(this._approvingRefTestIds, ids);
    return this._dataService.approveRefTests(ids, this._destroyRef, {
      onSuccess: ({ successCount, failedCount, errorCode }) => {
        if (successCount > 0) {
          this._selectionManager.clearSelection();
          this._bannerService.success(
            this._translateService.instant('ref_tests.list.approve_success', {
              count: successCount,
            }),
          );
        }
        if (failedCount > 0) {
          this.showBatchFailure('ref_tests.list.approve_partial_error', failedCount, errorCode);
        }
      },
      onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.approve_error'),
      onComplete: () => this.removeIds(this._approvingRefTestIds, ids),
    });
  });

  readonly rejectDialog = this.guardedDialog<string>('reject', (ids, reason, bannerManager) => {
    this.addIds(this._rejectingRefTestIds, ids);
    return this._dataService.rejectRefTests(ids, reason, this._destroyRef, {
      onSuccess: ({ successCount, failedCount }) => {
        if (successCount > 0) {
          this._selectionManager.clearSelection();
          this._bannerService.success(
            this._translateService.instant('ref_tests.list.reject_success', {
              count: successCount,
            }),
          );
        }
        if (failedCount > 0) {
          bannerManager?.error(
            this._translateService.instant('ref_tests.list.reject_partial_error', {
              count: failedCount,
            }),
          );
        }
      },
      onError: error => this.commandFailed(error, bannerManager, 'ref_tests.list.reject_error'),
      onComplete: () => this.removeIds(this._rejectingRefTestIds, ids),
    });
  });
}

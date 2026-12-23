import { DestroyRef, effect, inject, Service, signal, WritableSignal } from '@angular/core';
import { TranslateService } from '@ngx-translate/core';
import { Banner } from '../../../services/banner';
import { createDialogOperation } from '../../../shared/utils/dialog-utils';
import { RetiredRecords } from '../../services/ref-test-cache-updater';
import { RefTestData, QueueOutcome } from '../../services/ref-test-data';
import { RefTestLocalStateManager } from './ref-test-local-state-manager';
import { RefTestSelectionManager } from './ref-test-selection-manager';
import { IResetOptions, RefTestNode } from './types';

export function remainingSelection(selection: Set<string>, queued: Set<string>): Set<string> {
  return new Set([...selection].filter((id) => !queued.has(id)));
}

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
  private readonly retirement = inject(RetiredRecords);

  constructor() {
    effect(() => {
      const selected = this._selectionManager.selectedIds();
      const concealed = [...selected].filter(id => this.retirement.isConcealed(id));
      if (!concealed.length) return;
      for (const dialog of [
        this.deleteDialog, this.sendInvitationsDialog, this.sendResultsDialog,
        this.generateReportDialog, this.resetDialog, this.reviveDialog,
        this.approveDialog, this.rejectDialog,
      ]) {
        if (dialog.show()) dialog.bannerManager().clear();
        dialog.cancel();
      }
      this._selectionManager.selectedIds.set(remainingSelection(selected, new Set(concealed)));
    });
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

  private getSelectedIds = () => {
    const ids = [...this._selectionManager.selectedIds()];
    // An open confirmation refers to the selection as a whole.
    return ids.some(id => this.retirement.isConcealed(id)) ? [] : ids;
  };

  // ========================================================================
  // DIALOG OPERATIONS
  // ========================================================================

  readonly deleteDialog = createDialogOperation((ids, _, bannerManager) => {
    this.addIds(this._deletingRefTestIds, ids);
    return this._dataService.deleteRefTests(ids, this._destroyRef, {
      onSuccess: (deletedIds) => {
        this._localStateManager.markAsDeleted(deletedIds);
        this._selectionManager.clearSelection();
        this._bannerService.success(
          this._translateService.instant('ref_tests.list.delete_success'),
        );
      },
      onError: () =>
        bannerManager?.error(this._translateService.instant('ref_tests.list.delete_error')),
      onComplete: () => this.removeIds(this._deletingRefTestIds, ids),
    });
  }, this.getSelectedIds);

  private acknowledgeMail(ids: string[], outcome: QueueOutcome): void {
    const queued = new Set(outcome.queuedIds);
    this._selectionManager.selectedIds.update((selection) =>
      remainingSelection(selection, queued),
    );
    const rejected = ids.filter((id) => !queued.has(id)).length;
    const message = this._translateService.instant('mail_queued', { queued: queued.size, rejected });
    if (rejected || !queued.size) this._bannerService.warning(message);
    else this._bannerService.success(message);
  }

  readonly sendInvitationsDialog = createDialogOperation<RefTestNode[]>(
    (ids, allRefTests, bannerManager) => {
      const filtered = ids.filter(
        (id) => allRefTests.find((t) => t.id === id)?.status === 'PENDING',
      );
      this.addIds(this._sendingInvitationIds, filtered);
      return this._dataService.sendInvitations(filtered, this._destroyRef, {
        onSuccess: (outcome) => this.acknowledgeMail(ids, outcome),
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.invitations_error')),
        onComplete: () => this.removeIds(this._sendingInvitationIds, filtered),
      });
    },
    this.getSelectedIds,
  );

  readonly sendResultsDialog = createDialogOperation<RefTestNode[]>(
    (ids, allRefTests, bannerManager) => {
      const filtered = ids.filter(
        (id) => allRefTests.find((t) => t.id === id)?.status === 'COMPLETED',
      );
      this.addIds(this._sendingResultsIds, filtered);
      return this._dataService.sendResults(filtered, this._destroyRef, {
        onSuccess: (outcome) => this.acknowledgeMail(ids, outcome),
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.results_error')),
        onComplete: () => this.removeIds(this._sendingResultsIds, filtered),
      });
    },
    this.getSelectedIds,
  );

  readonly generateReportDialog = createDialogOperation((ids, _, bannerManager) => {
    return this._dataService.generateReport(ids, this._destroyRef, {
      onSuccess: (result) => {
        if (result.success) {
          this._selectionManager.clearSelection();
          this._bannerService.success(
            this._translateService.instant('report_queued'),
            this._translateService.instant('ref_tests.list.report.ref_test_count', {
              count: result.refTestCount,
            }),
          );
        } else {
          bannerManager?.error(this._translateService.instant('ref_tests.list.report_error'));
        }
      },
      onError: () => {
        bannerManager?.error(this._translateService.instant('ref_tests.list.report_error'));
      },
    });
  }, this.getSelectedIds);

  readonly resetDialog = createDialogOperation<IResetOptions>((ids, options, bannerManager) => {
    this.addIds(this._resettingRefTestIds, ids);
    return this._dataService.resetRefTests(
      { ids, resetType: options.resetType, regenerateToken: options.regenerateToken },
      this._destroyRef,
      {
        onSuccess: ({ successCount, failedCount }) => {
          if (successCount > 0) {
            this._selectionManager.clearSelection();
            this._bannerService.success(
              this._translateService.instant('ref_tests.list.reset_success', {
                count: successCount,
              }),
            );
          }
          if (failedCount > 0) {
            bannerManager?.error(
              this._translateService.instant('ref_tests.list.reset_partial_error', {
                count: failedCount,
              }),
            );
          }
        },
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.reset_error')),
        onComplete: () => this.removeIds(this._resettingRefTestIds, ids),
      },
    );
  }, this.getSelectedIds);

  readonly reviveDialog = createDialogOperation((ids, _, bannerManager) => {
    this.addIds(this._revivingRefTestIds, ids);
    return this._dataService.reviveRefTests(ids, this._destroyRef, {
      onSuccess: ({ successCount, failedCount }) => {
        if (successCount > 0) {
          this._selectionManager.clearSelection();
          this._bannerService.success(
            this._translateService.instant('ref_tests.list.revive_success', {
              count: successCount,
            }),
          );
        }
        if (failedCount > 0) {
          bannerManager?.error(
            this._translateService.instant('ref_tests.list.revive_partial_error', {
              count: failedCount,
            }),
          );
        }
      },
      onError: () =>
        bannerManager?.error(this._translateService.instant('ref_tests.list.revive_error')),
      onComplete: () => this.removeIds(this._revivingRefTestIds, ids),
    });
  }, this.getSelectedIds);

  readonly approveDialog = createDialogOperation((ids, _, bannerManager) => {
    this.addIds(this._approvingRefTestIds, ids);
    return this._dataService.approveRefTests(ids, this._destroyRef, {
      onSuccess: ({ successCount, failedCount }) => {
        if (successCount > 0) {
          this._selectionManager.clearSelection();
          this._bannerService.success(
            this._translateService.instant('ref_tests.list.approve_success', {
              count: successCount,
            }),
          );
        }
        if (failedCount > 0) {
          bannerManager?.error(
            this._translateService.instant('ref_tests.list.approve_partial_error', {
              count: failedCount,
            }),
          );
        }
      },
      onError: () =>
        bannerManager?.error(this._translateService.instant('ref_tests.list.approve_error')),
      onComplete: () => this.removeIds(this._approvingRefTestIds, ids),
    });
  }, this.getSelectedIds);

  readonly rejectDialog = createDialogOperation<string>((ids, reason, bannerManager) => {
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
      onError: () =>
        bannerManager?.error(this._translateService.instant('ref_tests.list.reject_error')),
      onComplete: () => this.removeIds(this._rejectingRefTestIds, ids),
    });
  }, this.getSelectedIds);
}

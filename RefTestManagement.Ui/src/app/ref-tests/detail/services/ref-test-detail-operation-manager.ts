import { DestroyRef, effect, inject, Service } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RetiredRecords } from '../../services/ref-test-cache-updater';
import { Router } from '@angular/router';
import { TranslateService } from '@ngx-translate/core';
import {
  ExtendRefTestTimeInput,
  GetRefTestByIdQuery,
  RegenerateRefTestTokenInput,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsInput,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../graphql/generated';
import { Banner } from '../../../services/banner';
import { createDialogOperation } from '../../../shared/utils/dialog-utils';
import { IResetOptions } from '../../list/services/types';
import { RefTestData } from '../../services/ref-test-data';
import { editFailure } from './edit-outcome';
import { RefTestDetailData } from './ref-test-detail-data';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

@Service({ autoProvided: false })
export class RefTestDetailOperationManager {
  // ========================================================================
  // INJECTIONS
  // ========================================================================
  private readonly _dataService = inject(RefTestData);
  private readonly _translateService = inject(TranslateService);
  private readonly _router = inject(Router);
  private readonly _detailDataService = inject(RefTestDetailData);
  private readonly _bannerService = inject(Banner);
  private readonly _destroyRef = inject(DestroyRef);

  // ========================================================================
  // DIALOG OPERATIONS
  // ========================================================================

  private readonly activeIds = () => {
    const record = this._detailDataService.refTestData();
    return record ? [record.id] : [];
  };

  constructor() {
    effect(() => {
      if (!this._detailDataService.participantConcealed()) return;
      this._bannerService.clear();
      for (const dialog of [
        this.deleteDialog, this.sendResultDialog, this.sendInvitationDialog, this.resetDialog,
        this.reviveDialog, this.approveDialog, this.rejectDialog, this.updateRefTestConfigurationDialog,
        this.updateRefTestNotificationSettingsDialog, this.extendRefTestTimeDialog,
        this.regenerateRefTestTokenDialog,
      ]) {
        if (dialog.show()) dialog.bannerManager().clear();
        dialog.cancel();
      }
    });
    inject(RetiredRecords).retired.pipe(takeUntilDestroyed()).subscribe(id => {
      if (this._detailDataService.refTestId() && this._detailDataService.refTestId() !== id) return;
      for (const dialog of [
        this.deleteDialog, this.sendResultDialog, this.sendInvitationDialog, this.resetDialog,
        this.reviveDialog, this.approveDialog, this.rejectDialog, this.updateRefTestDetailsDialog,
        this.updateRefTestConfigurationDialog, this.updateRefTestNotificationSettingsDialog,
        this.extendRefTestTimeDialog, this.regenerateRefTestTokenDialog,
      ]) {
        if (dialog.show()) dialog.bannerManager().clear();
        dialog.cancel();
      }
    });
  }

  readonly deleteDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.deleteRefTests(ids, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.delete_success'),
          );
          // A confirmed retirement already navigates even if its event arrived first.
          if (this._detailDataService.refTestId() === ids[0]) void this._router.navigate(['/ref-tests']);
        },
        onError: () => {
          bannerManager?.error(this._translateService.instant('ref_tests.detail.delete_error'));
        },
      }),
    this.activeIds,
  );

  readonly sendResultDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.sendResults(ids, this._destroyRef, {
        onSuccess: ({ queuedIds }) => {
          const queued = queuedIds.length;
          const message = this._translateService.instant('mail_queued', { queued, rejected: ids.length - queued });
          if (queued) this._bannerService.success(message);
          else this._bannerService.warning(message);
        },
        onError: () => {
          bannerManager?.error(this._translateService.instant('ref_tests.detail.results_error'));
        },
      }),
    this.activeIds,
  );

  readonly sendInvitationDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.sendInvitations(ids, this._destroyRef, {
        onSuccess: ({ queuedIds }) => {
          const queued = queuedIds.length;
          const message = this._translateService.instant('mail_queued', { queued, rejected: ids.length - queued });
          if (queued) this._bannerService.success(message);
          else this._bannerService.warning(message);
        },
        onError: () => {
          bannerManager?.error(this._translateService.instant('ref_tests.detail.invitation_error'));
        },
      }),
    this.activeIds,
  );

  readonly resetDialog = createDialogOperation<IResetOptions>(
    (ids, options, bannerManager) =>
      this._dataService.resetRefTests(
        { ids, resetType: options.resetType, regenerateToken: options.regenerateToken },
        this._destroyRef,
        {
          onSuccess: ({ successCount, failedCount }) => {
            if (successCount > 0) {
              this._bannerService.success(
                this._translateService.instant('ref_tests.detail.reset.success'),
              );
            }
            if (failedCount > 0) {
              bannerManager?.error(this._translateService.instant('ref_tests.detail.reset.error'));
            }
          },
          onError: () =>
            bannerManager?.error(this._translateService.instant('ref_tests.list.reset_error')),
        },
      ),
    this.activeIds,
  );

  readonly reviveDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.reviveRefTests(ids, this._destroyRef, {
        onSuccess: ({ successCount, failedCount }) => {
          if (successCount > 0) {
            this._bannerService.success(
              this._translateService.instant('ref_tests.detail.revive.success'),
            );
          }
          if (failedCount > 0) {
            bannerManager?.error(this._translateService.instant('ref_tests.detail.revive.error'));
          }
        },
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.revive_error')),
      }),
    this.activeIds,
  );

  readonly approveDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.approveRefTests(ids, this._destroyRef, {
        onSuccess: ({ successCount, failedCount }) => {
          if (successCount > 0) {
            this._bannerService.success(
              this._translateService.instant('ref_tests.list.approve_success', { count: 1 }),
            );
          }
          if (failedCount > 0) {
            bannerManager?.error(this._translateService.instant('ref_tests.list.approve_error'));
          }
        },
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.approve_error')),
      }),
    this.activeIds,
  );

  readonly rejectDialog = createDialogOperation<string>(
    (ids, reason, bannerManager) =>
      this._dataService.rejectRefTests(ids, reason, this._destroyRef, {
        onSuccess: ({ successCount, failedCount }) => {
          if (successCount > 0) {
            this._bannerService.success(
              this._translateService.instant('ref_tests.list.reject_success', { count: 1 }),
            );
          }
          if (failedCount > 0) {
            bannerManager?.error(this._translateService.instant('ref_tests.list.reject_error'));
          }
        },
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.reject_error')),
      }),
    this.activeIds,
  );

  readonly updateRefTestDetailsDialog = createDialogOperation<UpdateRefTestDetailsInput, RefTest>(
    (_, updatedData, bannerManager, isCurrent) =>
      this._detailDataService.editParticipantDetails(updatedData, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.edit_participant.success'),
          );
        },
        onError: error => {
          if (!isCurrent() || this._destroyRef.destroyed ||
              updatedData.id !== this._detailDataService.refTestId()) return;
          bannerManager.error(this.editError(error, 'ref_tests.detail.edit_participant.error'));
          if (this.isConflict(error)) this._detailDataService.reconcileWrite();
        },
      }),
    this.activeIds,
  );

  private isConflict(error: unknown): boolean {
    const failure = error as { errors?: Array<{ extensions?: { code?: string } }> };
    return !!failure?.errors?.some(item => item.extensions?.code === 'CONCURRENT_MODIFICATION');
  }

  private editError(error: unknown, fallback: string): string {
    return this._translateService.instant(this.isConflict(error) ? 'ref_tests.detail.review_edit' : fallback);
  }

  readonly updateRefTestConfigurationDialog = createDialogOperation<
    UpdateRefTestConfigurationInput,
    RefTest
  >((_, updatedData, bannerManager, isCurrent) =>
    this._detailDataService.updateRefTestConfiguration(updatedData, {
      onSuccess: () => {
        if (String(updatedData.id) !== this._detailDataService.refTestId()) return;
        if (this._destroyRef.destroyed || !isCurrent()) return;
        this._bannerService.success(
          this._translateService.instant('ref_tests.detail.edit_configuration.success'),
        );
      },
      onError: error => {
        if (String(updatedData.id) !== this._detailDataService.refTestId()) return;
        if (this._destroyRef.destroyed || !isCurrent()) return;
        const reason = editFailure('updateRefTestConfiguration', error).message;
        bannerManager?.error(this._translateService.instant(reason ?? 'ref_tests.detail.edit_configuration.error'));
      },
    }),
    this.activeIds,
  );

  readonly updateRefTestNotificationSettingsDialog = createDialogOperation<
    UpdateRefTestNotificationSettingsInput,
    RefTest
  >((_, updatedData, bannerManager, isCurrent) =>
    this._detailDataService.updateRefTestNotificationSettings(updatedData, {
      onSuccess: () => {
        if (String(updatedData.id) !== this._detailDataService.refTestId()) return;
        if (this._destroyRef.destroyed || !isCurrent()) return;
        this._bannerService.success(
          this._translateService.instant('ref_tests.detail.edit_notification_settings.success'),
        );
      },
      onError: error => {
        if (String(updatedData.id) !== this._detailDataService.refTestId()) return;
        if (this._destroyRef.destroyed || !isCurrent()) return;
        const reason = editFailure('updateRefTestNotificationSettings', error).message;
        bannerManager?.error(this._translateService.instant(reason ?? 'ref_tests.detail.edit_notification_settings.error'));
      },
    }),
    this.activeIds,
  );

  readonly extendRefTestTimeDialog = createDialogOperation<ExtendRefTestTimeInput, RefTest>(
    (_, updatedData, bannerManager) =>
      this._detailDataService.extendRefTestTime(updatedData, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.extend_time.success'),
          );
        },
        onError: () => {
          bannerManager?.error(
            this._translateService.instant('ref_tests.detail.extend_time.error'),
          );
        },
      }),
    this.activeIds,
  );

  readonly regenerateRefTestTokenDialog = createDialogOperation<RegenerateRefTestTokenInput>(
    (_, updatedData, bannerManager) =>
      this._detailDataService.regenerateRefTestToken(updatedData, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.regenerate_token.success'),
          );
        },
        onError: () => {
          bannerManager?.error(
            this._translateService.instant('ref_tests.detail.regenerate_token.error'),
          );
        },
      }),
    this.activeIds,
  );
}

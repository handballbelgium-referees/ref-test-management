import { DestroyRef, effect, inject, Service, signal } from '@angular/core';
import { Router } from '@angular/router';
import { TranslateService } from '@ngx-translate/core';
import {
  ExtendRefTestTimeInput,
  GetRefTestByIdQuery,
  RecipientCorrectionOutcome,
  RegenerateRefTestTokenInput,
  ResetRefTestsInput,
  ReviveRefTestsInput,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsInput,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../graphql/generated';
import { PermissionsService } from '../../../auth/services/permissions';
import { Auth } from '../../../auth/services/auth';
import { Permissions } from '../../../auth/models/permissions';
import { FeatureAction, FeatureCapabilities } from '../../../services/feature-capabilities';
import { Banner, IsolatedBannerManager } from '../../../services/banner';
import { createDialogOperation, DialogOperationCallback } from '../../../shared/utils/dialog-utils';
import { ResultEmailRequest } from '../../list/services/types';
import { featureErrorKey, refTestAccessDenied, RefTestData } from '../../services/ref-test-data';
import { detailBase, RefTestDetailData } from './ref-test-detail-data';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

// Editors keep a stable snapshot so a change to an unrelated field permission
// cannot reset a draft. Retain the protected fields each editor actually uses.
function editor<T>(callback: DialogOperationCallback<T>, targets: () => string[], include?: 'questions' | 'publication') {
  const dialog = createDialogOperation<T, RefTest>(callback, targets);
  return {
    ...dialog,
    initiate(row?: RefTest) {
      dialog.initiate(row && {
        ...detailBase(row),
        ...(include === 'questions' ? { questions: row.questions } : {}),
        ...(include === 'publication' ? { publication: row.publication } : {}),
      });
    },
  };
}

export interface RetakeWarning {
  request: Omit<ReviveRefTestsInput, 'ids'> | undefined;
  fingerprint: string;
  answerKeyExposed: boolean;
}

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
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly resultRequest = new ResultEmailRequest();

  constructor() {
    const session = inject(Auth).session;
    effect(() => {
      if (!this._detailDataService.canReview() && this.updateRefTestConfigurationDialog.initialData()?.questions) {
        this.updateRefTestConfigurationDialog.cancel();
      }
      if (!this._detailDataService.canViewSession()) {
        for (const dialog of [this.resetDialog, this.reviveDialog, this.updateRefTestNotificationSettingsDialog]) {
          if (dialog.initialData()?.publication?.examSessionId) {
            dialog.cancel();
            this.reopening.set(null);
            this.replacementRequired.set(false);
          }
        }
      }
    });
    if (session) this._destroyRef.onDestroy(session.onRetire(() => {
      this.resultRequest.clear();
      this.replacementRequired.set(false);
      this.reopening.set(null);
      this.correctionFailure.set(null);
      for (const dialog of [
        this.deleteDialog, this.sendResultDialog, this.sendInvitationDialog, this.resetDialog,
        this.reviveDialog, this.approveDialog, this.rejectDialog, this.updateRefTestDetailsDialog,
        this.updateRefTestConfigurationDialog, this.updateRefTestNotificationSettingsDialog,
        this.extendRefTestTimeDialog, this.regenerateRefTestTokenDialog,
      ]) {
        dialog.cancel();
        dialog.bannerManager().clear?.();
      }
    }));
  }

  // createDialogOperation evaluates its target getter on both open and confirmation.
  private targets(permission: string, ...actions: FeatureAction[]): string[] {
    const test = this._detailDataService.refTestData();
    return test && !this._detailDataService.reconcilingFields() && this.permissions.hasPermission(permission) &&
      actions.every(action => this.features.has(action)) ? [test.id] : [];
  }

  // ========================================================================
  // DIALOG OPERATIONS
  // ========================================================================

  readonly deleteDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.deleteRefTests(ids, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.delete_success'),
          );
          // Navigate back to list after successful delete
          this._router.navigate(['/ref-tests']);
        },
        onError: error => {
          if (this.handleDenial(error)) return;
          bannerManager?.error(this._translateService.instant('ref_tests.detail.delete_error'));
        },
      }),
    () => this.targets(Permissions.RefTests.Delete, 'DeleteTests'),
  );

  readonly sendResultDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._detailDataService.sendResults(this._destroyRef, {
        onSuccess: queued => {
          this.resultRequest.clear();
          this._detailDataService.refreshDetail();
          if (queued.length) {
            this._bannerService.success(this._translateService.instant('publicationWarnings.queued', { count: queued.length }));
          } else {
            this._bannerService.error(this._translateService.instant('ref_tests.detail.results_error'));
          }
        },
        onError: error => {
          const held = error instanceof Error && error.message === 'REFTEST_RESULT_HELD';
          if (held || this.handleDenial(error)) {
            this.resultRequest.clear();
            this.sendResultDialog.cancel();
            if (held) {
              this._detailDataService.refreshDetail();
              this._bannerService.error(this._translateService.instant('publicationWarnings.resultHeld'));
            }
            return;
          }
          bannerManager?.error(this._translateService.instant('ref_tests.detail.results_error'));
        },
      }, this.resultRequest.idFor(ids)),
    () => this.targets(Permissions.RefTests.SendResults, 'RequestResults'),
  );

  readonly sendInvitationDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.sendInvitations(ids, this._destroyRef, {
        onSuccess: sent => {
          if (!sent.length) {
            this._bannerService.error(this._translateService.instant('scheduleApproval.invite'));
            this._detailDataService.refreshSchedules();
            return;
          }
          this._detailDataService.refreshDetail();
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.invitation_sent'),
          );
        },
        onError: error => {
          if (this.handleDenial(error)) return;
          bannerManager?.error(this._translateService.instant('ref_tests.detail.invitation_error'));
        },
      }),
    () => this.targets(Permissions.RefTests.SendInvitations, 'RequestInvitations', 'DispatchInvitations'),
  );

  readonly replacementRequired = signal(false);
  readonly reopening = signal<RetakeWarning | null>(null);

  private handleDenial(error: unknown): boolean {
    const message = featureErrorKey(error);
    if (message) {
      this.reopening.set(null);
      this._detailDataService.refreshSchedules();
      this._bannerService.warning(this._translateService.instant(message));
      return true;
    }
    const denied = refTestAccessDenied(error);
    if (!denied) return false;
    this.reopening.set(null);
    this.permissions.refresh();
    this._detailDataService.refreshSchedules();
    this._bannerService.error(this._translateService.instant('examDetail.denied'));
    return true;
  }

  private retakeError(
    error: unknown, fallback: string, request: RetakeWarning['request'], manager?: IsolatedBannerManager,
  ): void {
    this.reopening.set(null);
    if (this.handleDenial(error)) {
      this.resetDialog.cancel();
      this.reviveDialog.cancel();
      return;
    }
    let key = fallback;
    switch (error instanceof Error && error.message) {
      case 'REFTEST_REOPEN_REQUIRED':
        if (error instanceof Error && 'reopeningFingerprint' in error &&
            typeof error.reopeningFingerprint === 'string' && error.reopeningFingerprint) {
          this.reopening.set({
            request, fingerprint: error.reopeningFingerprint,
            answerKeyExposed: 'answerKeyExposed' in error && error.answerKeyExposed === true,
          });
          manager?.warning(this._translateService.instant('publicationWarnings.review'));
          return;
        }
        break;
      case 'REFTEST_ALREADY_PUBLISHED':
        this.resetDialog.cancel();
        this._detailDataService.refreshDetail();
        this._bannerService.error(this._translateService.instant('publicationWarnings.published'));
        return;
      case 'REFTEST_WINDOW_CLOSED':
        this.replacementRequired.set(true);
        key = 'scheduleEdit.replacement';
        break;
      case 'REFTEST_SCHEDULE_STALE':
      case 'REFTEST_INVALID_STATUS':
        this.resetDialog.cancel();
        this.reviveDialog.cancel();
        this._detailDataService.refreshSchedules();
        this._bannerService.error(this._translateService.instant('scheduleEdit.stale'));
        return;
      case 'REFTEST_SCHEDULE_INVALID': key = 'examSchedule.invalid'; break;
    }
    manager?.error(this._translateService.instant(key));
  }

  readonly resetDialog = editor<Omit<ResetRefTestsInput, 'ids'>>(
    (_, options, bannerManager) =>
      this._detailDataService.resetRefTests(
        options,
        this._destroyRef,
        {
          onSuccess: () => this._bannerService.success(
            this._translateService.instant('ref_tests.detail.reset.success'),
          ),
          onError: error => this.retakeError(error, 'ref_tests.list.reset_error', options, bannerManager),
        },
      ),
    () => this.targets(Permissions.RefTests.Reset),
    'publication',
  );

  readonly reviveDialog = editor<Omit<ReviveRefTestsInput, 'ids'> | undefined>(
    (_, options, bannerManager) =>
      this._detailDataService.reviveRefTests(this._destroyRef, {
        onSuccess: () => this._bannerService.success(
          this._translateService.instant('ref_tests.detail.revive.success'),
        ),
        onError: error => this.retakeError(error, 'ref_tests.list.revive_error', options, bannerManager),
      }, options),
    () => this.targets(Permissions.RefTests.Revive, 'Revive'),
    'publication',
  );

  readonly approveDialog = createDialogOperation(
    (ids, _, bannerManager) =>
      this._dataService.approveRefTests(ids, this._destroyRef, {
        onSuccess: ({ successCount, failedCount, errorCode }) => {
          if (successCount > 0) {
            this._detailDataService.refreshSchedules();
            this._bannerService.success(
              this._translateService.instant('ref_tests.list.approve_success', { count: 1 }),
            );
          }
          if (failedCount > 0) {
            this._bannerService.error(this._translateService.instant(
              errorCode === 'REFTEST_WINDOW_CLOSED' ? 'scheduleApproval.closed' : 'ref_tests.list.approve_error',
            ));
            this._detailDataService.refreshSchedules();
          }
        },
        onError: () =>
          bannerManager?.error(this._translateService.instant('ref_tests.list.approve_error')),
      }),
    () => this.targets(Permissions.RefTests.Approve),
  );

  readonly rejectDialog = createDialogOperation<string>(
    (ids, reason, bannerManager) =>
      this._dataService.rejectRefTests(ids, reason, this._destroyRef, {
        onSuccess: ({ successCount, failedCount }) => {
          if (successCount > 0) {
            this._detailDataService.refreshDetail();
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
    () => this.targets(Permissions.RefTests.Approve),
  );

  readonly correctionFailure = signal<{ dialog?: IsolatedBannerManager; code: string } | null>(null);
  private readonly participantMessages: Record<RecipientCorrectionOutcome, string> = {
    UNCHANGED: 'success',
    REVOKED: 'revoked',
    REQUESTED: 'requested',
    CARRIED: 'carried',
    AWAITING_APPROVAL: 'approval',
    INELIGIBLE: 'closed',
    RECONCILIATION: 'reconcile',
  };

  private participantMessage(key: string): string {
    return this._translateService.instant('ref_tests.detail.edit_participant.' + key);
  }

  readonly updateRefTestDetailsDialog = editor<UpdateRefTestDetailsInput>(
    (_, updatedData, bannerManager) =>
      this._detailDataService.editParticipantDetails(updatedData, this._destroyRef, {
        onStart: () => {
          bannerManager?.clear();
        },
        onSuccess: outcome => {
          this.correctionFailure.set(null);
          const message = this.participantMessage(this.participantMessages[outcome]);
          if (outcome === 'RECONCILIATION') this._bannerService.warning(message, '', 0);
          else this._bannerService.success(message);
        },
        onError: error => {
          const code = error instanceof Error ? error.message : 'REFTEST_OUTCOME_UNKNOWN';
          this.correctionFailure.set({ dialog: bannerManager, code });
          // A refresh unmounts the editor. Keep the next step visible on the page.
          if (code === 'REFTEST_OUTCOME_UNKNOWN' || code === 'RECIPIENT_STALE') {
            this._bannerService.warning(this.participantMessage(code === 'RECIPIENT_STALE' ? 'stale' : 'unknown'), '', 0);
          } else if (code === 'REFTEST_FORBIDDEN') {
            this.handleDenial(error);
          } else if (code === 'RECIPIENT_REVIEW_REQUIRED') {
            bannerManager?.error(this.participantMessage('review'), '', 0);
          } else if (code === 'RECIPIENT_CONFIRMATION_REQUIRED') {
            bannerManager?.warning(this.participantMessage('confirm'), '', 0);
          } else if (updatedData.resendInvitation && featureErrorKey(error)) {
            // The capability link may already have unmounted the editor.
            this._bannerService.warning(this.participantMessage('unavailable'), '', 0);
          } else if (updatedData.resendInvitation &&
            (code === 'REFTEST_WINDOW_CLOSED' || code === 'RECIPIENT_INVITATION_UNAVAILABLE')) {
            // Preserve the draft. The dialog offers an explicit choice to proceed without mail.
            return;
          } else {
            bannerManager?.error(this.participantMessage('error'));
          }
        },
      }),
    () => this.targets(Permissions.RefTests.UpdateDetails),
  );

  readonly updateRefTestConfigurationDialog = editor<UpdateRefTestConfigurationInput>((_, updatedData, bannerManager) =>
    this._detailDataService.updateRefTestConfiguration(updatedData, this._destroyRef, {
      onSuccess: () => {
        this._bannerService.success(
          this._translateService.instant('ref_tests.detail.edit_configuration.success'),
        );
      },
      onError: error => {
        if (this.handleDenial(error)) return;
        bannerManager?.error(
          this._translateService.instant('ref_tests.detail.edit_configuration.error'),
        );
      },
    }),
    () => this.targets(Permissions.RefTests.UpdateConfiguration, 'ChangeConfiguration'),
    'questions',
  );

  readonly updateRefTestNotificationSettingsDialog = editor<UpdateRefTestNotificationSettingsInput>((_, updatedData, bannerManager) =>
    this._detailDataService.updateRefTestNotificationSettings(updatedData, this._destroyRef, {
      onSuccess: () => {
        this._bannerService.success(
          this._translateService.instant('ref_tests.detail.edit_notification_settings.success'),
        );
      },
      onError: error => {
        if (this.handleDenial(error)) {
          this.updateRefTestNotificationSettingsDialog.cancel();
          return;
        }
        bannerManager?.error(
          this._translateService.instant('ref_tests.detail.edit_notification_settings.error'),
        );
      },
    }),
    () => this.targets(Permissions.RefTests.UpdateNotifications),
    'publication',
  );

  readonly extendRefTestTimeDialog = editor<ExtendRefTestTimeInput>(
    (_, updatedData, bannerManager) =>
      this._detailDataService.extendRefTestTime(updatedData, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.extend_time.success'),
          );
        },
        onError: error => {
          if (this.handleDenial(error)) return;
          bannerManager?.error(
            this._translateService.instant('ref_tests.detail.extend_time.error'),
          );
        },
      }),
    () => this.targets(Permissions.RefTests.ExtendTime, 'GrantExtraTime'),
  );

  readonly regenerateRefTestTokenDialog = editor<RegenerateRefTestTokenInput>(
    (_, updatedData, bannerManager) =>
      this._detailDataService.regenerateRefTestToken(updatedData, this._destroyRef, {
        onSuccess: () => {
          this._bannerService.success(
            this._translateService.instant('ref_tests.detail.regenerate_token.success'),
          );
        },
        onError: error => {
          if (this.handleDenial(error)) return;
          bannerManager?.error(
            this._translateService.instant('ref_tests.detail.regenerate_token.error'),
          );
        },
      }),
    () => this._detailDataService.canRotateLink() ? this.targets(Permissions.RefTests.RegenerateToken, 'RotateLink') : [],
  );
}

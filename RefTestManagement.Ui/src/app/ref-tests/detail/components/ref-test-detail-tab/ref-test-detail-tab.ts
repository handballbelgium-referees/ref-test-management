import {
  Component,
  computed,
  effect,
  inject,
  signal,
} from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import {
  ExtendRefTestTimeInput,
  ResetRefTestsInput,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsInput,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../../graphql/generated';
import { Permissions } from '../../../../auth/models/permissions';
import { PermissionsService } from '../../../../auth/services/permissions';
import { FeatureCapabilities } from '../../../../services/feature-capabilities';
import { RefTestDetailData } from '../../services/ref-test-detail-data';
import { RefTestDetailOperationManager } from '../../services/ref-test-detail-operation-manager';
import { DetailsCard } from './components/details-card/details-card';
import { ExtendTimeDialog } from './components/dialogs/extend-time-dialog/extend-time-dialog';
import { RegenerateTokenDialog } from './components/dialogs/regenerate-token-dialog/regenerate-token-dialog';
import { RescheduleDialog } from './components/dialogs/reschedule-dialog/reschedule-dialog';
import { ClosedWindow, Replacement, ResetRefTestDialog } from './components/dialogs/reset-ref-test-dialog/reset-ref-test-dialog';
import { ReviveRefTestDialog } from './components/dialogs/revive-ref-test-dialog/revive-ref-test-dialog';
import { UpdateConfigurationDialog } from './components/dialogs/update-configuration-dialog/update-configuration-dialog';
import { UpdateDetailsDialog } from './components/dialogs/update-details-dialog/update-details-dialog';
import { UpdateNotificationSettingsDialog } from './components/dialogs/update-notification-settings-dialog/update-notification-settings-dialog';
import { ScoresCard } from './components/scores-card/scores-card';
import { StatusInfoCard } from './components/status-info-card/status-info-card';
import { TestInfoCard } from './components/test-info-card/test-info-card';
import { TimelineCard } from './components/timeline-card/timeline-card';

@Component({
  selector: 'app-ref-test-detail-tab',
  imports: [
    TranslatePipe,
    DetailsCard,
    TestInfoCard,
    StatusInfoCard,
    TimelineCard,
    ScoresCard,
    UpdateDetailsDialog,
    UpdateConfigurationDialog,
    UpdateNotificationSettingsDialog,
    ExtendTimeDialog,
    RegenerateTokenDialog,
    RescheduleDialog,
    ResetRefTestDialog,
    ReviveRefTestDialog,
  ],
  providers: [RefTestDetailOperationManager],
  templateUrl: './ref-test-detail-tab.html',
})
export class RefTestDetailTab {
  private readonly _dataService = inject(RefTestDetailData);
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  protected readonly operationManager = inject(RefTestDetailOperationManager);

  protected readonly refTest = this._dataService.refTestData;
  protected readonly published = computed(() => !!this.refTest()?.publication?.scorePublishedAtUtc);
  protected readonly invitationSent = computed(() => !!this.refTest()?.invitationSent);
  protected readonly canConfigure = computed(() => this.features.has('ChangeConfiguration') &&
    this.permissions.hasPermission(Permissions.RefTests.UpdateConfiguration));
  protected readonly canRotate = computed(() => this._dataService.canRotateLink() &&
    this.permissions.hasPermission(Permissions.RefTests.RegenerateToken));
  protected readonly canExtend = computed(() => this.features.has('GrantExtraTime') &&
    this.permissions.hasPermission(Permissions.RefTests.ExtendTime));
  protected readonly canReset = computed(() => this.permissions.hasPermission(Permissions.RefTests.Reset) &&
    (this.features.has('SoftReset') || (this.features.has('HardReset') && this._dataService.canReplaceLink())));
  protected readonly canRevive = computed(() => this.permissions.hasPermission(Permissions.RefTests.Revive) &&
    this.features.has('Revive') && this._dataService.canReplaceLink());
  protected readonly canEditNotifications = computed(() => {
    const test = this.refTest();
    if (!test || test.isAnonymized || !this.permissions.hasPermission(Permissions.RefTests.UpdateNotifications)) return false;
    // Staff may still opt out of existing automation when new enrollment is off.
    const change = this.features.has('ChangeNotifications');
    return (test.status === 'PENDING' && !test.invitationSent &&
      (test.sendInvitationsAutomatically || change && this.features.has('NewAutoInvitations'))) ||
      (test.status !== 'EXPIRED' && (!test.resultsSent || this.published()) &&
      (test.sendResultsAutomatically || change && this.features.has('NewAutoResults')));
  });
  protected readonly canEditPublishedNotifications = computed(() => {
    const test = this.refTest();
    return this.published() && test.resultsSent && test.status === 'COMPLETED' && !test.isAnonymized &&
      this.canEditNotifications();
  });
  protected readonly rescheduling = signal(false);
  protected readonly canReschedule = computed(() => {
    const test = this.refTest();
    return !!test?.schedule && !!test.canReschedule && !test.isAnonymized &&
      ['PENDING', 'PENDING_APPROVAL', 'REJECTED'].includes(test.status) &&
      this.features.has('MoveAttemptWindow') && this.permissions.hasPermission(Permissions.RefTests.Reschedule);
  });

  protected readonly closedWindow = computed<ClosedWindow | undefined>(() => {
    const test = this.operationManager.resetDialog.initialData() ?? this.operationManager.reviveDialog.initialData();
    // Closed sessions need explicit dates even for an unscheduled legacy attempt.
    if (!test?.schedule || (!test.publication?.closedAtUtc && !this.operationManager.replacementRequired() &&
        (!test.scheduledAt || Date.parse(test.schedule.startBeforeUtc) > Date.now()))) {
      return undefined;
    }
    return {
      schedule: test.schedule,
      version: test.version,
      durationMinutes: test.maxTimeInMinutes,
      canReplace: this.features.has('MoveAttemptWindow') && this.permissions.hasPermission(Permissions.RefTests.Reschedule),
      automaticInvitations: test.sendInvitationsAutomatically,
    };
  });

  constructor() {
    effect(() => {
      const current = this.refTest();
      if (!this.canReschedule()) this.rescheduling.set(false);
      const manager = this.operationManager;
      const editors = [
        [manager.updateRefTestDetailsDialog, this.permissions.hasPermission(Permissions.RefTests.UpdateDetails)],
        [manager.updateRefTestConfigurationDialog, this.canConfigure()],
        [manager.updateRefTestNotificationSettingsDialog, this.canEditNotifications()],
        [manager.extendRefTestTimeDialog, this.canExtend()],
        [manager.regenerateRefTestTokenDialog, this.canRotate()],
        [manager.resetDialog, this.canReset()],
        [manager.reviveDialog, this.canRevive()],
      ] as const;
      for (const [dialog, allowed] of editors) {
        const original = dialog.initialData();
        if (original && (!allowed || current?.id !== original.id || current.status !== original.status ||
          current.isAnonymized || current.version !== original.version)) dialog.cancel();
      }
    });
  }

  protected beginRetake(action: 'reset' | 'revive'): void {
    if (action === 'reset' ? !this.canReset() : !this.canRevive()) return;
    this.operationManager.reopening.set(null);
    this.operationManager.replacementRequired.set(false);
    const dialog = action === 'reset' ? this.operationManager.resetDialog : this.operationManager.reviveDialog;
    dialog.initiate(this.refTest());
  }

  protected refreshSchedule(saved = false): void {
    if (saved) this.rescheduling.set(false);
    this._dataService.refreshSchedules();
  }

  protected readonly canViewResults = computed(() =>
    this.permissions.hasPermission(Permissions.RefTests.ViewDetail) ||
    this.permissions.hasPermission(Permissions.RefTests.ViewDetailQuestions),
  );

  protected confirmUpdateDetails(input: UpdateRefTestDetailsInput): void {
    if (input.id !== this.refTest()?.id || !this.operationManager.updateRefTestDetailsDialog.show()) return;
    this.operationManager.updateRefTestDetailsDialog.confirm(input);
  }

  protected confirmUpdateConfiguration(input: UpdateRefTestConfigurationInput): void {
    if (input.id !== this.refTest()?.id || !this.canConfigure() || !this.operationManager.updateRefTestConfigurationDialog.show()) return;
    this.operationManager.updateRefTestConfigurationDialog.confirm(input);
  }

  protected confirmUpdateNotificationSettings(input: UpdateRefTestNotificationSettingsInput): void {
    if (input.id !== this.refTest()?.id || !this.canEditNotifications() ||
      !this.operationManager.updateRefTestNotificationSettingsDialog.show()) return;
    this.operationManager.updateRefTestNotificationSettingsDialog.confirm(input);
  }

  protected extendTime(input: ExtendRefTestTimeInput): void {
    if (!this.canExtend() || !this.operationManager.extendRefTestTimeDialog.show()) return;
    this.operationManager.extendRefTestTimeDialog.confirm(input);
  }

  protected confirmRegenerateToken(): void {
    if (!this.canRotate() || !this.operationManager.regenerateRefTestTokenDialog.show()) return;
    this.operationManager.regenerateRefTestTokenDialog.confirm({
      refTestId: this.refTest().id,
    });
  }

  protected confirmReset(options: Omit<ResetRefTestsInput, 'ids'>): void {
    if (!this.canReset() || this.published() || !this.operationManager.resetDialog.show()) return;
    this.operationManager.resetDialog.confirm(options);
  }

  protected confirmRevive(replacement?: Replacement): void {
    if (!this.canRevive() || !this.operationManager.reviveDialog.show()) return;
    this.operationManager.reviveDialog.confirm(replacement);
  }
}

import {
  Component,
  computed,
  effect,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { onlyCompleteData } from 'apollo-angular';
import { map } from 'rxjs';
import {
  ExtendRefTestTimeInput,
  GetScoreConfigurationGQL,
  ResetRefTestsInput,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsInput,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../../graphql/generated';
import { Permissions } from '../../../../auth/models/permissions';
import { PermissionsService } from '../../../../auth/services/permissions';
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
  protected readonly operationManager = inject(RefTestDetailOperationManager);

  protected readonly refTest = this._dataService.refTestData;
  protected readonly rescheduling = signal(false);
  protected readonly canReschedule = computed(() => {
    const test = this.refTest();
    return !!test?.schedule && !!test.canReschedule && !test.isAnonymized &&
      ['PENDING', 'PENDING_APPROVAL', 'REJECTED'].includes(test.status) &&
      this.permissions.hasPermission(Permissions.RefTests.Reschedule);
  });

  protected readonly closedWindow = computed<ClosedWindow | undefined>(() => {
    const test = this.operationManager.resetDialog.initialData() ?? this.operationManager.reviveDialog.initialData();
    // Stored windows always have an opening. A null scheduledAt denotes a legacy unscheduled test.
    if (!test?.scheduledAt || !test.schedule ||
        (!this.operationManager.replacementRequired() && Date.parse(test.schedule.startBeforeUtc) > Date.now())) {
      return undefined;
    }
    return {
      schedule: test.schedule,
      version: test.version,
      durationMinutes: test.maxTimeInMinutes,
      canReplace: this.permissions.hasPermission(Permissions.RefTests.Reschedule),
    };
  });

  constructor() {
    effect(() => {
      const current = this.refTest();
      if (!this.canReschedule()) this.rescheduling.set(false);
      const { resetDialog, reviveDialog } = this.operationManager;
      const original = resetDialog.initialData() ?? reviveDialog.initialData();
      if (!original) return;
      const permission = resetDialog.show() ? Permissions.RefTests.Reset : Permissions.RefTests.Revive;
      if (current?.id !== original.id || current.status !== original.status || current.isAnonymized ||
          current.version !== original.version || !this.permissions.hasPermission(permission)) {
        resetDialog.cancel();
        reviveDialog.cancel();
      }
    });
  }

  protected beginRetake(action: 'reset' | 'revive'): void {
    this.operationManager.replacementRequired.set(false);
    const dialog = action === 'reset' ? this.operationManager.resetDialog : this.operationManager.reviveDialog;
    dialog.initiate(this.refTest());
  }

  protected refreshSchedule(saved = false): void {
    if (saved) this.rescheduling.set(false);
    this._dataService.refreshSchedules();
  }

  protected readonly regenerateTokenDialog = viewChild(RegenerateTokenDialog);
  protected readonly showRegenerateTokenDialog = signal(false);

  private readonly _passingPercentage = toSignal(
    inject(GetScoreConfigurationGQL)
      .watch()
      .valueChanges.pipe(
        onlyCompleteData(),
        map((result) => result.data.scoreConfiguration.passingPercentage),
      ),
    { initialValue: 0 },
  );

  protected readonly hasScore = computed(() => {
    const refTest = this.refTest();
    return refTest && refTest.questionScore !== null && refTest.questionScore !== undefined;
  });

  protected readonly isPassed = computed(() => {
    const refTest = this.refTest();
    if (!refTest) return false;
    const percentage = refTest.percentage;
    return (
      percentage !== null && percentage !== undefined && percentage >= this._passingPercentage()
    );
  });

  protected confirmUpdateDetails(input: UpdateRefTestDetailsInput): void {
    this.operationManager.updateRefTestDetailsDialog.confirm(input);
  }

  protected confirmUpdateConfiguration(input: UpdateRefTestConfigurationInput): void {
    this.operationManager.updateRefTestConfigurationDialog.confirm(input);
  }

  protected confirmUpdateNotificationSettings(input: UpdateRefTestNotificationSettingsInput): void {
    this.operationManager.updateRefTestNotificationSettingsDialog.confirm(input);
  }

  protected extendTime(input: ExtendRefTestTimeInput): void {
    this.operationManager.extendRefTestTimeDialog.confirm(input);
  }

  protected confirmRegenerateToken(): void {
    this.operationManager.regenerateRefTestTokenDialog.confirm({
      refTestId: this.refTest().id,
    });
  }

  protected confirmReset(options: Omit<ResetRefTestsInput, 'ids'>): void {
    this.operationManager.resetDialog.confirm(options);
  }

  protected confirmRevive(replacement?: Replacement): void {
    this.operationManager.reviveDialog.confirm(replacement);
  }
}

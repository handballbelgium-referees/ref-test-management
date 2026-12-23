import { configurationAvailable, notificationFields } from '../../services/edit-eligibility';
import {
  Component,
  ElementRef,
  Renderer2,
  computed,
  effect,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { Permissions } from '../../../../auth/models/permissions';
import { PermissionsService } from '../../../../auth/services/permissions';
import { toSignal } from '@angular/core/rxjs-interop';
import { onlyCompleteData } from 'apollo-angular';
import { map } from 'rxjs';
import {
  ExtendRefTestTimeInput,
  GetScoreConfigurationGQL,
  UpdateRefTestConfigurationInput,
  UpdateRefTestDetailsInput,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../../graphql/generated';
import { IResetOptions } from '../../../list/services/types';
import { RefTestDetailData } from '../../services/ref-test-detail-data';
import { RefTestDetailOperationManager } from '../../services/ref-test-detail-operation-manager';
import { DetailsCard } from './components/details-card/details-card';
import { ExtendTimeDialog } from './components/dialogs/extend-time-dialog/extend-time-dialog';
import { RegenerateTokenDialog } from './components/dialogs/regenerate-token-dialog/regenerate-token-dialog';
import { ResetRefTestDialog } from './components/dialogs/reset-ref-test-dialog/reset-ref-test-dialog';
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
    ResetRefTestDialog,
    ReviveRefTestDialog,
  ],
  providers: [RefTestDetailOperationManager],
  templateUrl: './ref-test-detail-tab.html',
})
export class RefTestDetailTab {
  protected readonly _dataService = inject(RefTestDetailData);
  protected readonly permissions = inject(PermissionsService);
  protected readonly Permissions = Permissions;
  protected readonly operationManager = inject(RefTestDetailOperationManager);

  protected readonly refTest = this._dataService.refTestData;

  protected readonly configurationAllowed = computed(() =>
    this.permissions.hasPermission(Permissions.RefTests.UpdateConfiguration) &&
    configurationAvailable(this._dataService.eligibility()));
  protected readonly notificationAccess = computed(() => notificationFields(this._dataService.eligibility()));
  protected readonly notificationsAllowed = computed(() =>
    this.permissions.hasPermission(Permissions.RefTests.UpdateNotifications) &&
    this.notificationAccess().available);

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

  private readonly host: HTMLElement = inject(ElementRef).nativeElement;

  protected focusDetails(): void {
    // The edit trigger disappeared. The active tab remains available after dismissal.
    this.host.closest('app-ref-test-detail')?.querySelector<HTMLElement>('nav a[aria-current="page"]')?.focus();
  }

  constructor() {
    // The parent loading branch would destroy the routed draft. Hide its summary
    // and the mounted editor together until the bounded access check finishes.
    const renderer = inject(Renderer2);
    effect(onCleanup => {
      if (!this._dataService.verifyingAccess() || this._dataService.participantConcealed()) return;
      const host = this.host.closest('app-ref-test-detail');
      if (!host) return;
      renderer.setAttribute(host, 'hidden', '');
      onCleanup(() => renderer.removeAttribute(host, 'hidden'));
    });
    effect(() => {
      this._dataService.editing.set(this.operationManager.updateRefTestDetailsDialog.show() ||
        this.operationManager.updateRefTestConfigurationDialog.show() ||
        this.operationManager.updateRefTestNotificationSettingsDialog.show());
    });
  }

  ngOnDestroy(): void {
    this._dataService.editing.set(false);
  }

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
    if (this._dataService.participantReady()) this.operationManager.updateRefTestDetailsDialog.confirm(input);
  }

  protected confirmUpdateConfiguration(input: UpdateRefTestConfigurationInput): void {
    if (this.configurationAllowed()) this.operationManager.updateRefTestConfigurationDialog.confirm(input);
  }

  protected confirmUpdateNotificationSettings(input: UpdateRefTestNotificationSettingsInput): void {
    if (this.notificationsAllowed()) this.operationManager.updateRefTestNotificationSettingsDialog.confirm(input);
  }

  protected extendTime(input: ExtendRefTestTimeInput): void {
    this.operationManager.extendRefTestTimeDialog.confirm(input);
  }

  protected confirmRegenerateToken(): void {
    this.operationManager.regenerateRefTestTokenDialog.confirm({
      refTestId: this.refTest().id,
    });
  }

  protected confirmReset(options: IResetOptions): void {
    this.operationManager.resetDialog.confirm(options);
  }

  protected confirmRevive(): void {
    this.operationManager.reviveDialog.confirm();
  }
}

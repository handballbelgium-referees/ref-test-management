import { Component, computed, DestroyRef, effect, inject, untracked } from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import {
  ActivatedRoute,
  NavigationEnd,
  Router,
  RouterLink,
  RouterLinkActive,
  RouterOutlet,
} from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { catchError, EMPTY, filter, map, tap, timer } from 'rxjs';
import { RefTestStatus } from '../../../../graphql/generated';
import { HasPermission } from '../../auth/directives/has-permission.directive';
import { Permissions } from '../../auth/models/permissions';
import { PermissionsService } from '../../auth/services/permissions';
import { FeatureCapabilities } from '../../services/feature-capabilities';
import { IsolatedBannerManager } from '../../services/banner';
import { Banner } from '../../shared/components/banner/banner';
import { ApproveRefTestsDialog } from '../list/components/dialogs/approve-ref-tests-dialog/approve-ref-tests-dialog';
import { DeleteRefTestsDialog } from '../list/components/dialogs/delete-ref-tests-dialog/delete-ref-tests-dialog';
import { RejectRefTestsDialog } from '../list/components/dialogs/reject-ref-tests-dialog/reject-ref-tests-dialog';
import { SendInvitationsDialog } from '../list/components/dialogs/send-invitations-dialog/send-invitations-dialog';
import { SendResultsDialog } from '../list/components/dialogs/send-results-dialog/send-results-dialog';
import { RefTestDetailData } from './services/ref-test-detail-data';
import { PublicationPanel } from './components/publication-panel/publication-panel';
import { RefTestDetailOperationManager } from './services/ref-test-detail-operation-manager';

@Component({
  selector: 'app-ref-test-detail',
  imports: [
    TranslatePipe,
    RouterLink,
    RouterLinkActive,
    RouterOutlet,
    SendInvitationsDialog,
    SendResultsDialog,
    PublicationPanel,
    DeleteRefTestsDialog,
    ApproveRefTestsDialog,
    RejectRefTestsDialog,
    Banner,
    HasPermission,
  ],
  providers: [RefTestDetailData, RefTestDetailOperationManager],
  templateUrl: './ref-test-detail.html',
})
export class RefTestDetail {
  private readonly _route = inject(ActivatedRoute);
  private readonly _router = inject(Router);
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _dataService = inject(RefTestDetailData);
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  private readonly translate = inject(TranslateService);
  protected readonly notices = new IsolatedBannerManager();
  protected readonly canReview = this._dataService.canReview;
  private readonly now = toSignal(timer(0, 1000).pipe(map(() => Date.now())), { initialValue: Date.now() });
  protected readonly operationManager = inject(RefTestDetailOperationManager);

  protected readonly refTestData = this._dataService.refTestData;
  protected readonly loading = this._dataService.loading;
  protected readonly Permissions = Permissions;

  constructor() {
    // Subscribe to ref test updates for the current ref test
    this._route.paramMap
      .pipe(
        map((params) => params.get('id')),
        filter((id): id is string => !!id),
        tap((currentId) => this._dataService.setRefTestId(currentId)),
        catchError(() => {
          return EMPTY;
        }),
        takeUntilDestroyed(this._destroyRef),
      )
      .subscribe();

    this._dataService.subscribeToRefTestUpdates(this._destroyRef).subscribe();

    this._router.events.pipe(
      filter(event => event instanceof NavigationEnd),
      takeUntilDestroyed(this._destroyRef),
    ).subscribe(() => {
      if (this._dataService.manualUpdates()) this._dataService.refreshDetail();
    });

    effect(() => {
      if (this._dataService.retired()) return;
      if (!this.permissions.hasPermission(Permissions.RefTests.ViewDetail)) {
        this._dataService.clearDetail();
      } else if (!this.canReview() && this._route.firstChild?.snapshot.routeConfig?.path === 'questions') {
        void this._router.navigate(['details'], { relativeTo: this._route, replaceUrl: true });
      }
    });
    effect(() => {
      const current = this.refTestData();
      const manager = this.operationManager;
      if (!current || !this.canSendInvitation()) manager.sendInvitationDialog.cancel();
      if (!current || !this.canSendResults()) manager.sendResultDialog.cancel();
      if (!current || !this.canDelete()) manager.deleteDialog.cancel();
      if (!current || !this.canApprove()) manager.approveDialog.cancel();
      if (!current || !this.canReject()) manager.rejectDialog.cancel();
    });
    effect(() => {
      if (this._dataService.retired()) {
        this.notices.clear();
        return;
      }
      this.translate.currentLang();
      const fallback = this._dataService.manualUpdates();
      const unavailable = this.features.status() === 'unavailable';
      const paused = this.invitationPaused();
      untracked(() => {
        this.notices.clear();
        if (unavailable) this.notices.warning(this.translate.instant('featureAccess.unavailable'), '', 0);
        else if (paused) this.notices.info(this.translate.instant('featureAccess.paused'), '', 0);
        if (fallback) this.notices.info(this.translate.instant('examDirectory.manualUpdates'), '', 0);
      });
    });
  }

  protected refresh(): void {
    this._dataService.refreshSchedules();
  }

  // Computed properties for actions
  protected readonly isAnonymized = computed(() => this.refTestData()?.isAnonymized);
  protected readonly canDelete = computed(() => !!this.refTestData() &&
    this.permissions.hasPermission(Permissions.RefTests.Delete) && this.features.has('DeleteTests'));

  protected readonly windowClosed = computed(() => {
    const test = this.refTestData();
    if (!test?.schedule || test.isAnonymized) return false;
    // Legacy unscheduled approvals still receive a new interval on approval.
    const needsWindow = test.status === 'PENDING' ||
      (!!test.scheduledAt && (test.status === 'PENDING_APPROVAL' || test.status === 'REJECTED'));
    return needsWindow && Date.parse(test.schedule.startBeforeUtc) <= this.now();
  });

  private readonly eligibleInvitation = computed(() =>
    this.permissions.hasPermission(Permissions.RefTests.SendInvitations) && this.features.has('RequestInvitations') &&
    this.refTestData()?.status === 'PENDING' && !this.isAnonymized() && !this.windowClosed());
  private readonly invitationPaused = computed(() => this.eligibleInvitation() && !this.features.has('DispatchInvitations'));
  protected readonly canSendInvitation = computed(() => this.eligibleInvitation() && this.features.has('DispatchInvitations'));

  protected readonly canSendResults = computed(() => {
    return this.features.has('RequestResults') && this.permissions.hasPermission(Permissions.RefTests.SendResults)
      && this.refTestData()?.status === 'COMPLETED' && !this.isAnonymized()
      && !!this.refTestData().publication?.scorePublishedAtUtc;
  });

  protected readonly invitationSummary = computed(() => {
    const refTest = this.refTestData();
    const participant = { name: refTest.name, email: refTest.email };
    return {
      newInvitations: refTest.invitationSent ? [] : [participant],
      resendInvitations: refTest.invitationSent ? [participant] : [],
    };
  });

  protected readonly resultsSummary = computed(() => {
    const refTest = this.refTestData();
    const participant = { name: refTest.name, email: refTest.email };
    return {
      newResults: refTest.resultsSent ? [] : [participant],
      resendResults: refTest.resultsSent ? [participant] : [],
    };
  });

  protected readonly refTestsToDelete = computed(() => {
    const refTest = this.refTestData();
    return [{ name: refTest.name, email: refTest.email }];
  });

  protected readonly canApprove = computed(() => {
    const s = this.refTestData()?.status;
    return this.permissions.hasPermission(Permissions.RefTests.Approve) &&
      (s === 'PENDING_APPROVAL' || s === 'REJECTED') && !this.isAnonymized() && !this.windowClosed();
  });

  protected readonly canReject = computed(
    () => this.permissions.hasPermission(Permissions.RefTests.Approve) &&
      this.refTestData()?.status === 'PENDING_APPROVAL' && !this.isAnonymized(),
  );

  protected readonly refTestForApproval = computed(() => {
    const refTest = this.refTestData();
    return [{
      id: refTest.id, name: refTest.name, email: refTest.email,
      schedule: refTest.schedule, scheduledAt: refTest.scheduledAt,
    }];
  });

  protected getStatusClass(status: RefTestStatus): string {
    switch (status) {
      case 'COMPLETED':
        return 'bg-success-100 text-success-800';
      case 'IN_PROGRESS':
        return 'bg-blue-100 text-blue-800';
      case 'EXPIRED':
        return 'bg-red-100 text-red-800';
      case 'PENDING_APPROVAL':
        return 'bg-orange-100 text-orange-800';
      case 'REJECTED':
        return 'bg-error-100 text-error-800';
      case 'PENDING':
      default:
        return 'bg-yellow-100 text-yellow-800';
    }
  }

  protected navigateBack(): void {
    this._router.navigate(['/ref-tests']);
  }

  // ========================================================================
  // DIALOG OPERATIONS
  // ========================================================================

  protected confirmSendInvitation(): void {
    if (this.canSendInvitation()) this.operationManager.sendInvitationDialog.confirm();
  }

  protected confirmSendResults(): void {
    if (this.canSendResults()) this.operationManager.sendResultDialog.confirm();
  }

  protected confirmDelete(): void {
    if (this.canDelete()) this.operationManager.deleteDialog.confirm();
  }

  protected confirmApprove(): void {
    if (this.canApprove()) this.operationManager.approveDialog.confirm();
  }

  protected confirmReject(reason: string): void {
    if (this.canReject()) this.operationManager.rejectDialog.confirm(reason);
  }
}

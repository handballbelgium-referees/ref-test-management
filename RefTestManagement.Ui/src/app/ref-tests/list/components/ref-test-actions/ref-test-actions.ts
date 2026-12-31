import { Component, effect, inject, input, output, signal } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { RefTestOperationManager } from '../../services/ref-test-operation-manager';

@Component({
  selector: 'app-ref-test-actions',
  imports: [TranslatePipe],
  templateUrl: './ref-test-actions.html',
  styleUrl: './ref-test-actions.css',
  host: {
    class: 'block',
  },
})
export class RefTestActions {
  protected readonly menuOpen = signal(false);
  protected readonly allowed = inject(RefTestOperationManager).allowed;

  readonly selectedCount = input.required<number>();
  readonly hasCompletedRefTestsSelected = input.required<boolean>();
  readonly hasPendingRefTestsSelected = input.required<boolean>();
  readonly hasInProgressOrCompletedRefTestsSelected = input.required<boolean>();
  readonly hasExpiredRefTestsSelected = input.required<boolean>();
  readonly hasApprovableRefTestsSelected = input.required<boolean>();
  readonly hasPendingApprovalRefTestsSelected = input.required<boolean>();
  readonly hasAnonymizedRefTestsSelected = input.required<boolean>();
  readonly sendingInvitations = input.required<boolean>();
  readonly sendingResults = input.required<boolean>();
  readonly deletingRefTests = input.required<boolean>();
  readonly generatingReport = input.required<boolean>();
  readonly resettingRefTests = input.required<boolean>();
  readonly revivingRefTests = input.required<boolean>();
  readonly approvingRefTests = input.required<boolean>();
  readonly rejectingRefTests = input.required<boolean>();

  protected readonly sendInvitations = output<void>();
  protected readonly sendResults = output<void>();
  protected readonly deleteSelected = output<void>();
  protected readonly generateReport = output<void>();
  protected readonly resetSelected = output<void>();
  protected readonly reviveSelected = output<void>();
  protected readonly approveSelected = output<void>();
  protected readonly rejectSelected = output<void>();

  constructor() {
    effect(() => {
      if (!this.selectedCount()) this.menuOpen.set(false);
    });
  }

  protected toggleMenu(): void {
    this.menuOpen.set(!this.menuOpen());
  }

  protected onSendInvitations(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().invitations) this.sendInvitations.emit();
  }

  protected onSendResults(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().results) this.sendResults.emit();
  }

  protected onDeleteSelected(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().delete) this.deleteSelected.emit();
  }

  protected onGenerateReport(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().report) this.generateReport.emit();
  }

  protected onResetSelected(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().reset) this.resetSelected.emit();
  }

  protected onReviveSelected(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().revive) this.reviveSelected.emit();
  }

  protected onApproveSelected(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().approve) this.approveSelected.emit();
  }

  protected onRejectSelected(event: Event): void {
    event.stopPropagation();
    this.menuOpen.set(false);
    if (this.allowed().reject) this.rejectSelected.emit();
  }
}

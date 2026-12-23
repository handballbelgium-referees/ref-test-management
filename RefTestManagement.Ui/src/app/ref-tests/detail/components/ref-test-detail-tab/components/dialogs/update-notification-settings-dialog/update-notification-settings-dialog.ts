import { notificationFields } from '../../../../../services/edit-eligibility';
import { editBaseline, reconcile, type EditSnapshot as RefTest } from '../../../../../services/edit-baseline';
import {
  afterRenderEffect,
  ElementRef,
  viewChild,
  Component,
  computed,
  input,
  output,
  signal,
} from '@angular/core';
import { disabled, form, FormField, required } from '@angular/forms/signals';
import { TranslatePipe } from '@ngx-translate/core';
import {
  RefTestStatus,
  UpdateRefTestNotificationSettingsInput,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';

interface INotificationSettings {
  id: string;
  sendInvitationsAutomatically: boolean;
  sendResultsAutomatically: boolean;
  status: RefTestStatus;
  invitationSent: boolean;
  resultsSent: boolean;
}

@Component({
  selector: 'app-update-notification-settings-dialog',
  imports: [TranslatePipe, FormField, Banner, Dialog],
  templateUrl: './update-notification-settings-dialog.html',
})
export class UpdateNotificationSettingsDialog {
  protected readonly settingsModel = signal<INotificationSettings>({
    id: '',
    sendInvitationsAutomatically: false,
    sendResultsAutomatically: false,
    status: 'PENDING',
    invitationSent: false,
    resultsSent: false,
  });

  protected readonly settingsForm = form(this.settingsModel, (schema) => {
    required(schema.id);
    disabled(schema.sendInvitationsAutomatically, () => !this.canEditInvitations());
    disabled(schema.sendResultsAutomatically, () => !this.canEditResults());
  });

  readonly refreshing = input(false);
  readonly failed = input(false);
  readonly uncertain = input(false);
  // Pending permission checks suspend the editor without destroying its draft.
  readonly checking = input(false);
  readonly allowed = input.required<boolean>();
  readonly fields = input.required<ReturnType<typeof notificationFields>>();
  protected readonly retry = output<void>();
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly initialData = input.required<RefTest | undefined>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<UpdateRefTestNotificationSettingsInput>();
  protected readonly cancel = output<void>();
  protected readonly edit = editBaseline(
    () => this.show() ? this.initialData() : undefined,
    (latest, previous) => this.merge(latest, previous),
  );

  private readonly notice = viewChild<ElementRef<HTMLElement>>('notice');
  protected readonly available = computed(() => {
    const record = this.initialData();
    return !!record && this.allowed() && notificationFields(record).available;
  });

  constructor() {
    afterRenderEffect(() => this.notice()?.nativeElement.focus());
  }

  protected readonly ready = computed(() => {
    const current = this.edit.baseline();
    return !!current?.editRevision && current === this.initialData() && !current.isAnonymized &&
      this.show() && this.available() && !this.edit.conflict() && !this.loading() &&
      current.delivery?.invitation !== 'processing' && current.delivery?.result !== 'processing' &&
      !this.refreshing() && !this.failed();
  });

  protected readonly canEditInvitations = computed(() =>
    this.fields().invitations && notificationFields(this.settingsModel()).invitations);
  protected readonly canEditResults = computed(() =>
    this.fields().results && notificationFields(this.settingsModel()).results);

  private merge(latest: RefTest, previous?: RefTest): boolean {
    const draft = previous ? this.settingsModel() : latest;
    const base = previous ?? latest;
    const invitations = reconcile(base.sendInvitationsAutomatically,
      draft.sendInvitationsAutomatically, latest.sendInvitationsAutomatically);
    const results = reconcile(base.sendResultsAutomatically,
      draft.sendResultsAutomatically, latest.sendResultsAutomatically);
    this.settingsModel.set({
      id: latest.id, status: latest.status,
      invitationSent: latest.invitationSent, resultsSent: latest.resultsSent,
      sendInvitationsAutomatically: invitations.value, sendResultsAutomatically: results.value,
    });
    return !invitations.conflict && !results.conflict &&
      (this.canEditInvitations() || invitations.value === latest.sendInvitationsAutomatically) &&
      (this.canEditResults() || results.value === latest.sendResultsAutomatically);
  }

  protected readonly canSave = computed(() => this.ready() &&
    this.settingsForm().valid() &&
    (this.canEditInvitations() || this.canEditResults()));

  protected onSave(): void {
    if (!this.canSave()) {
      this.settingsForm().markAsTouched();
      return;
    }

    const data = this.settingsModel();

    this.confirm.emit({
      expectedRevision: this.edit.baseline()?.editRevision,
      id: data.id,
      sendInvitationsAutomatically: this.canEditInvitations() ? data.sendInvitationsAutomatically : undefined,
      sendResultsAutomatically: this.canEditResults() ? data.sendResultsAutomatically : undefined,
    });
  }

  protected onBackdropClick(event: MouseEvent): void {
    if (event.target === event.currentTarget) {
      this.cancel.emit();
    }
  }
}

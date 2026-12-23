import {
  Component,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
} from '@angular/core';
import { email, form, FormField, required } from '@angular/forms/signals';
import { TranslatePipe } from '@ngx-translate/core';
import {
  GetRefTestByIdQuery,
  UpdateRefTestDetailsInput,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { RefTestDetailData } from '../../../../../services/ref-test-detail-data';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

interface IParticipantData {
  id: string;
  firstName: string;
  lastName: string;
  email: string;
}

@Component({
  selector: 'app-update-details-dialog',
  imports: [TranslatePipe, FormField, Banner, Dialog],
  templateUrl: './update-details-dialog.html',
})
export class UpdateDetailsDialog {
  protected readonly participantModel = signal<IParticipantData>({
    id: '',
    firstName: '',
    lastName: '',
    email: '',
  });

  protected readonly participantForm = form(this.participantModel, (schema) => {
    required(schema.id);
    required(schema.firstName, {
      message: 'ref_tests.detail.edit_participant.first_name_required',
    });
    required(schema.lastName, {
      message: 'ref_tests.detail.edit_participant.last_name_required',
    });
    required(schema.email, {
      message: 'ref_tests.detail.edit_participant.email_required',
    });
    email(schema.email, {
      message: 'ref_tests.detail.edit_participant.email_invalid',
    });
  });

  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly initialData = input.required<RefTest | undefined>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<UpdateRefTestDetailsInput>();
  protected readonly cancel = output<void>();

  protected readonly resend = signal(false);
  protected readonly changingAddress = computed(() => {
    const test = this.detail.refTestData();
    return test?.status === 'PENDING' &&
      test.email.trim().toUpperCase() !== this.participantModel().email.trim().toUpperCase();
  });
  protected readonly detail = inject(RefTestDetailData);
  private original?: IParticipantData;
  private readonly originalRevision = signal<string | undefined>(undefined);
  protected readonly conflict = signal(false);
  protected readonly canSave = computed(() => {
    return this.show() && !this.detail.participantConcealed() && !!this.originalRevision() && this.detail.participantReady() &&
      this.originalRevision() === this.detail.refTestData()?.editRevision &&
      this.initialData()?.id === this.detail.refTestData()?.id && this.participantForm().valid() && !this.loading() && !this.detail.refreshing() &&
      !this.detail.refreshFailed() && !this.conflict();
  });

  constructor() {
    effect(() => {
      if (!this.show()) {
        if (this.original) {
          this.participantForm().reset({ id: '', firstName: '', lastName: '', email: '' });
          this.resend.set(false);
          this.conflict.set(false);
        }
        this.original = undefined;
        this.originalRevision.set(undefined);
        return;
      }
      if (this.detail.participantConcealed()) {
        this.bannerManager().clear();
        return;
      }
      if (this.detail.participantGrantChecking()) return;
      const record = this.detail.refTestData();
      if (!record || record.id !== this.initialData()?.id || !this.detail.participantAllowed()) {
        this.cancel.emit();
        return;
      }
      // Never pair an open form with a newer revision from a background read.
      if (!this.original) this.load(this.initialData()!);
      const before = this.original!;
      if (this.originalRevision() !== record.editRevision || record.firstName !== before.firstName ||
          record.lastName !== before.lastName || record.email !== before.email) {
        this.conflict.set(true);
      }
    });
  }

  private load(record: RefTest): void {
    const { id, firstName, lastName, email } = record;
    this.originalRevision.set(record.editRevision);
    this.original = { id, firstName, lastName, email };
    this.conflict.set(false);
    this.resend.set(false);
    this.participantForm().reset(this.original);
  }

  protected reload(firstName: HTMLInputElement): void {
    const latest = this.detail.refTestData();
    if (!this.conflict() || !this.detail.participantReady() || this.loading() ||
        !latest || latest.id !== this.original?.id) return;
    this.load(latest);
    this.bannerManager().clear();
    firstName.focus();
  }

  protected retry(firstName: HTMLInputElement): void {
    if (!this.show() || !this.detail.refreshFailed() || this.detail.refreshing()) return;
    // Retry disappears on the next render. Move focus now and leave later user movement alone.
    firstName.focus();
    this.detail.refresh();
  }

  protected onConfirm(): void {
    if (!this.canSave()) return;

    const data = this.participantModel();

    this.confirm.emit({
      id: data.id,
      expectedRevision: this.originalRevision(),
      firstName: data.firstName,
      lastName: data.lastName,
      email: data.email,
      resendInvitation: this.changingAddress() && !!this.detail.refTestData()?.invitationSent && this.resend(),
    });
  }
}

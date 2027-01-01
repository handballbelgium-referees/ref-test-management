import {
  Component,
  computed,
  DestroyRef,
  DOCUMENT,
  effect,
  inject,
  input,
  linkedSignal,
  output,
  signal,
  untracked,
} from '@angular/core';
import { email, form, FormField, required } from '@angular/forms/signals';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  GetRefTestByIdQuery,
  UpdateRefTestDetailsInput,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { StaffSession } from '../../../../../../../auth/services/staff-session';
import { PermissionsService } from '../../../../../../../auth/services/permissions';
import { Permissions } from '../../../../../../../auth/models/permissions';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { RefTestDetailOperationManager } from '../../../../../services/ref-test-detail-operation-manager';
import { Banner } from '../../../../../../../shared/components/banner/banner';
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
  private readonly session = inject(StaffSession);
  private readonly permissions = inject(PermissionsService);
  private readonly editable = computed(() => this.session.phase() !== 'retired' &&
    this.permissions.hasPermission(Permissions.RefTests.ViewDetail) &&
    this.permissions.hasPermission(Permissions.RefTests.UpdateDetails));
  private readonly features = inject(FeatureCapabilities);
  private readonly operations = inject(RefTestDetailOperationManager);
  private readonly translate = inject(TranslateService);
  protected readonly warning = new IsolatedBannerManager();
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

  private readonly failure = computed(() => {
    if (!this.show()) return undefined;
    const failure = this.operations.correctionFailure();
    return failure?.dialog === this.bannerManager() ? failure?.code : undefined;
  });
  protected readonly correction = computed(() => {
    const original = this.initialData();
    if (!this.show() || !this.editable() || !original) return false;
    // The server's invariant casing can differ from JavaScript's Unicode expansion.
    const address = this.participantModel().email.trim();
    return !!address && (address.toUpperCase() !== original.email.trim().toUpperCase() ||
      (this.failure() === 'RECIPIENT_CONFIRMATION_REQUIRED' && address !== original.email.trim()));
  });
  protected readonly confirmed = linkedSignal({
    source: () => [this.show(), this.participantModel(), this.correction()],
    computation: () => false,
  });
  private readonly closed = signal(false);
  private readonly eligible = computed(() => {
    const test = this.initialData();
    return !!test?.invitationSent && test.status === 'PENDING' &&
      !test.isAnonymized && !test.startedAt && !test.completedAt && !this.closed() &&
      this.permissions.hasPermission(Permissions.RefTests.SendInvitations) &&
      this.features.has('RequestInvitations') && this.features.has('DispatchInvitations') &&
      !['RECIPIENT_INVITATION_UNAVAILABLE', 'REFTEST_WINDOW_CLOSED', 'FEATURE_DISABLED',
        'SETTINGS_UNAVAILABLE'].includes(this.failure() ?? '');
  });
  protected readonly showReplacement = computed(() => this.correction() && this.eligible());
  protected readonly replacement = linkedSignal({
    source: () => ({
      original: this.show() ? this.initialData() : undefined,
      email: this.participantModel().email,
      eligible: this.eligible(),
      verifying: this.features.status() === 'loading' &&
        this.permissions.hasPermission(Permissions.RefTests.SendInvitations),
    }),
    // Changing the draft must never turn a blocked request into implicit permission to defer.
    computation: (next, previous): 'none' | 'send' | 'blocked' => {
      if (!next.original || previous?.source.original !== next.original || previous.value === 'none') return 'none';
      // A pending refresh cannot authorize a send or erase a prior opt-in.
      if (next.verifying && next.email === previous.source.email) return previous.value;
      if (!next.eligible) return 'blocked';
      return previous.value === 'send' && next.email === previous.source.email ? 'send' : 'none';
    },
  });
  protected readonly mustDefer = computed(() => this.correction() && this.replacement() === 'blocked');

  protected readonly canSave = computed(() => {
    return this.show() && this.initialData()?.id === this.participantModel().id &&
      this.editable() && !this.session.locked() &&
      (this.replacement() !== 'send' || this.eligible()) &&
      (!this.correction() || this.confirmed()) && !this.mustDefer() &&
      this.participantForm().valid() && !this.loading();
  });

  constructor() {
    const body = inject(DOCUMENT).body;
    const destroy = inject(DestroyRef);
    destroy.onDestroy(this.session.onRetire(() => this.discard()));
    effect(onCleanup => {
      const deadline = this.show() && this.editable() && this.initialData()?.schedule?.startBeforeUtc;
      this.closed.set(false);
      if (!deadline) return;
      let timeout: ReturnType<typeof setTimeout>;
      const check = () => {
        const remaining = Date.parse(deadline) - Date.now();
        if (remaining > 0) timeout = setTimeout(check, Math.min(remaining, 2_147_483_647));
        else this.closed.set(true);
      };
      check();
      onCleanup(() => clearTimeout(timeout));
    });

    effect(() => {
      const changing = this.correction();
      this.translate.currentLang();
      untracked(() => {
        this.warning.clear();
        if (changing) this.warning.warning(
          this.translate.instant('ref_tests.detail.edit_participant.revoke'),
          this.translate.instant('ref_tests.detail.edit_participant.queued'), 0,
        );
      });
    });
    effect(onCleanup => {
      if (this.show()) {
        const overflow = body.style.overflow;
        body.style.overflow = 'hidden';
        onCleanup(() => { body.style.overflow = overflow; });
      }
    });

    effect(() => {
      if (this.show() && !this.editable()) {
        this.discard();
        this.cancel.emit();
        return;
      }
      const refTest = this.show() ? this.initialData() : undefined;
      // The hidden view does not read the checkbox signals. Reset them even when reopening the same row.
      this.confirmed.set(false);
      this.replacement.set('none');
      if (!refTest) {
        this.participantModel.set({ id: '', firstName: '', lastName: '', email: '' });
        return;
      }
      this.participantModel.set({
        id: refTest.id,
        firstName: refTest.firstName,
        lastName: refTest.lastName,
        email: refTest.email,
      });
    });
  }

  private discard(): void {
    this.participantModel.set({ id: '', firstName: '', lastName: '', email: '' });
    this.confirmed.set(false);
    this.replacement.set('none');
    this.warning.clear();
  }

  protected onConfirm(): void {
    if (!this.canSave() || !this.session.fresh()) return;
    const shown = this.initialData();
    if (!shown) return;
    const request = this.correction() && this.replacement() === 'send';
    if (request && shown.schedule && !(Date.parse(shown.schedule.startBeforeUtc) > Date.now())) {
      this.closed.set(true);
      return;
    }

    const data = this.participantModel();

    this.confirm.emit({
      id: data.id,
      expectedVersion: shown.version,
      confirmSameParticipant: this.correction() && this.confirmed(),
      resendInvitation: request,
      firstName: data.firstName,
      lastName: data.lastName,
      email: data.email,
    });
  }
}

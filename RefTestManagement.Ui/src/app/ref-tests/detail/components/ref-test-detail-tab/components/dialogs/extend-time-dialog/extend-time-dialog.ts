import {
  Component,
  computed,
  DOCUMENT,
  effect,
  inject,
  input,
  output,
  signal,
} from '@angular/core';
import { form, FormField, min, required } from '@angular/forms/signals';
import { TranslatePipe } from '@ngx-translate/core';
import {
  ExtendRefTestTimeInput,
  GetRefTestByIdQuery,
} from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

interface IExtendTimeData {
  id: string;
  additionalMinutes: number;
  currentMaxTime: number;
}

@Component({
  selector: 'app-extend-time-dialog',
  imports: [TranslatePipe, FormField, Banner, Dialog],
  templateUrl: './extend-time-dialog.html',
})
export class ExtendTimeDialog {
  private readonly features = inject(FeatureCapabilities);
  protected readonly extendTimeModel = signal<IExtendTimeData>({
    id: '',
    additionalMinutes: 15,
    currentMaxTime: 0,
  });

  protected readonly extendTimeForm = form(this.extendTimeModel, (schema) => {
    required(schema.additionalMinutes, {
      message: 'ref_tests.detail.extend_time.additional_minutes_required',
    });
    min(schema.additionalMinutes, 1, {
      message: 'ref_tests.detail.extend_time.additional_minutes_min',
    });
  });

  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly initialData = input.required<RefTest | undefined>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<ExtendRefTestTimeInput>();
  protected readonly cancel = output<void>();

  protected readonly canSave = computed(() => {
    return this.show() && this.features.has('GrantExtraTime') && this.initialData()?.id === this.extendTimeModel().id &&
      this.extendTimeForm().valid() && !this.loading();
  });

  protected readonly newMaxTime = computed(() => {
    return (this.initialData()?.maxTimeInMinutes ?? 0) + this.extendTimeModel().additionalMinutes;
  });

  constructor() {
    const body = inject(DOCUMENT).body;
    effect(onCleanup => {
      if (this.show()) {
        const overflow = body.style.overflow;
        body.style.overflow = 'hidden';
        onCleanup(() => { body.style.overflow = overflow; });
      }
    });

    effect(() => {
      const data = this.initialData();
      if (!data) return;
      this.extendTimeModel.set({
        id: data.id,
        additionalMinutes: 15,
        currentMaxTime: data.maxTimeInMinutes,
      });
    });
  }

  protected onConfirm(): void {
    if (!this.canSave()) return;
    if (this.extendTimeForm().invalid()) {
      this.extendTimeForm().markAsTouched();
      return;
    }

    const data = this.extendTimeModel();

    this.confirm.emit({
      id: data.id,
      additionalMinutes: data.additionalMinutes,
    });
  }
}

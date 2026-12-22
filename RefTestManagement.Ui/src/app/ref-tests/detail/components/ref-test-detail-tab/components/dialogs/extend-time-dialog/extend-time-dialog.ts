import { MAX_TEST_MINUTES } from '../../../../../../shared/ref-test-duration';
import {
  Component,
  computed,
  effect,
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
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

interface IExtendTimeData {
  id: string;
  additionalMinutes: number;
}

@Component({
  selector: 'app-extend-time-dialog',
  imports: [TranslatePipe, FormField, Banner, Dialog],
  templateUrl: './extend-time-dialog.html',
})
export class ExtendTimeDialog {
  protected readonly extendTimeModel = signal<IExtendTimeData>({
    id: '',
    additionalMinutes: 15,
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

  protected readonly currentMaxTime = computed(() => this.initialData()?.maxTimeInMinutes);
  protected readonly remaining = computed(() => {
    const current = this.currentMaxTime();
    return current && current > 0 ? Math.max(0, MAX_TEST_MINUTES - current) : 0;
  });
  protected readonly canSave = computed(() => this.newMaxTime() !== null && !this.loading());

  protected readonly newMaxTime = computed(() => {
    const current = this.currentMaxTime();
    const extra = this.extendTimeModel().additionalMinutes;
    return current != null && this.extendTimeForm().valid() && Number.isInteger(extra)
      && extra <= this.remaining()
      ? current + extra
      : null;
  });

  constructor() {
    effect(() => {
      if (this.show()) {
        document.body.style.overflow = 'hidden';
      } else {
        document.body.style.overflow = '';
      }
    });

    effect(() => {
      const data = this.initialData();
      if (!this.show() || !data) return;
      this.extendTimeModel.set({
        id: data.id,
        additionalMinutes: Math.min(15, this.remaining()),
      });
    });
  }

  protected onConfirm(): void {
    if (!this.canSave()) {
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

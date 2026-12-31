import {
  Component,
  computed,
  DOCUMENT,
  effect,
  inject,
  input,
  linkedSignal,
  model,
  output,
  Signal,
  signal,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { disabled, form, FormField } from '@angular/forms/signals';
import { TranslatePipe } from '@ngx-translate/core';
import { RefTestResetType, RefTestScheduleInput } from '../../../../../../../../../graphql/generated';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import { ExamSchedule } from '../../../../../../../shared/components/exam-schedule/exam-schedule';
import {
  resolveSchedule, scheduleDraft, ScheduleDraft, StaffSchedule,
} from '../../../../../../../shared/components/exam-schedule/schedule-time';

interface IResetOptions {
  resetType: RefTestResetType;
  regenerateToken: boolean;
}

export interface ClosedWindow {
  schedule: StaffSchedule;
  version: number;
  durationMinutes: number;
  canReplace: boolean;
}

export interface Replacement {
  expectedVersion: number;
  replacementSchedule: RefTestScheduleInput;
}

// Unlike an ordinary edit, reset/revive validates against ResolveLegacy's whole-second opening.
// Check the original fraction before Date.parse drops sub-millisecond ticks.
function retakeOpening(instant: string): string {
  if (!/\.\d*[1-9]/.test(instant)) return instant;
  const second = Date.parse(instant.replace(/\.\d+/, ''));
  return new Date(second + 1000).toISOString();
}

/** Reset and revive replace timing atomically with the original operation. */
@Component({
  selector: 'app-replacement-window',
  imports: [ExamSchedule, TranslatePipe],
  template: `
    @if (window().canReplace) {
      <p class="my-4 text-sm font-medium text-neutral-800">{{ 'scheduleEdit.replacement' | translate }}</p>
      <app-exam-schedule
        [(draft)]="draft"
        [currentOpening]="opening()"
        [durationMinutes]="window().durationMinutes"
        [disabled]="loading()"
      />
    } @else {
      <p class="mt-4 text-sm font-medium text-red-900" role="alert">
        {{ 'scheduleEdit.noReplacement' | translate }}
      </p>
    }
  `,
})
export class ReplacementWindow {
  readonly window = input.required<ClosedWindow>();
  readonly loading = input.required<boolean>();
  readonly draft = model.required<ScheduleDraft>();
  protected readonly opening = computed(() => retakeOpening(this.window().schedule.opensAtUtc));
}

export function replacementWindow(window: Signal<ClosedWindow | undefined>) {
  // A routine permission refresh must not overwrite edits. Revocation clears the draft.
  const initial = computed(() => window()?.canReplace ? window()?.schedule : undefined);
  const draft = linkedSignal(() => {
    const original = initial();
    return scheduleDraft(original && { ...original, opensAtUtc: retakeOpening(original.opensAtUtc) });
  });
  const value = computed<Replacement | null>(() => {
    const current = window();
    if (!current?.canReplace) return null;
    const replacementSchedule = resolveSchedule(draft(), retakeOpening(current.schedule.opensAtUtc));
    return replacementSchedule ? { expectedVersion: current.version, replacementSchedule } : null;
  });
  return { draft, value };
}

@Component({
  selector: 'app-reset-ref-test-dialog',
  imports: [TranslatePipe, FormField, FormsModule, Banner, Dialog, ReplacementWindow],
  templateUrl: './reset-ref-test-dialog.html',
})
export class ResetRefTestDialog {
  protected readonly resetOptionsModel = signal<IResetOptions>({
    resetType: 'SOFT',
    regenerateToken: false,
  });

  private readonly _previousResetType = signal<RefTestResetType>('SOFT');

  protected readonly isHardReset = computed(() => {
    return this.resetOptionsModel().resetType === 'HARD';
  });

  protected readonly resetOptionsForm = form(this.resetOptionsModel, (schema) => {
    disabled(schema.regenerateToken, () => this.isHardReset());
  });

  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  readonly closedWindow = input<ClosedWindow>();
  protected readonly replacement = replacementWindow(this.closedWindow);
  protected readonly confirm = output<IResetOptions & Partial<Replacement>>();
  protected readonly cancel = output<void>();

  constructor() {
    const body = inject(DOCUMENT).body;
    effect(onCleanup => {
      if (this.show()) {
        const overflow = body.style.overflow;
        body.style.overflow = 'hidden';
        onCleanup(() => { body.style.overflow = overflow; });
      }
    });

    // Auto-check regenerateToken when Hard Reset is selected, uncheck when switching to Soft Reset
    effect(() => {
      const currentModel = this.resetOptionsModel();
      const previousType = this._previousResetType();

      // Only act when reset type actually changes
      if (currentModel.resetType !== previousType) {
        this._previousResetType.set(currentModel.resetType);

        if (currentModel.resetType === 'HARD') {
          this.resetOptionsModel.set({
            ...currentModel,
            regenerateToken: true,
          });
        } else if (currentModel.resetType === 'SOFT') {
          this.resetOptionsModel.set({
            ...currentModel,
            regenerateToken: false,
          });
        }
      }
    });
  }

  protected onConfirm(): void {
    const replacement = this.replacement.value();
    if (this.loading() || (this.closedWindow() && !replacement)) return;
    if (this.resetOptionsForm().invalid()) {
      this.resetOptionsForm().markAsTouched();
      return;
    }

    this.confirm.emit({ ...this.resetOptionsModel(), ...replacement });
  }
}

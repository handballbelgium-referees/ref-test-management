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
import type { RetakeWarning } from '../../../../../services/ref-test-detail-operation-manager';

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
  acknowledgeReopening?: boolean;
  reopeningFingerprint?: string;
}

// Each edit replaces the computed request. Only the exact proposal reviewed by the server
// may carry its acknowledgement, including when a late response arrives after an edit.
export function reopeningReview(warning: Signal<RetakeWarning | null>, request: Signal<RetakeWarning['request']>) {
  const review = computed(() => {
    const current = warning();
    return current && current.request === request() ? current : null;
  });
  const accepted = linkedSignal({ source: review, computation: () => false });
  const blocked = computed(() => !!review() && !accepted());
  const confirmation = computed(() => {
    const current = review();
    return current && accepted() ? { acknowledgeReopening: true, reopeningFingerprint: current.fingerprint } : null;
  });
  return { review, accepted, blocked, confirmation };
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
      <h3 class="mt-6 flex items-center gap-2 border-t border-neutral-200 pt-4 font-semibold text-neutral-900">
        <svg class="size-5 shrink-0 text-primary-600" fill="none" stroke="currentColor" stroke-width="2" viewBox="0 0 24 24" aria-hidden="true">
          <rect x="3" y="5" width="18" height="16" rx="2" />
          <path stroke-linecap="round" d="M7 3v4m10-4v4M3 10h18M8 15h2m4 0h2" />
        </svg>
        {{ 'examSchedule.heading' | translate }}
      </h3>
      <p class="mb-4 mt-1 text-sm text-neutral-700">{{ 'scheduleEdit.replacement' | translate }}</p>
      <app-exam-schedule
        [(draft)]="draft"
        [currentOpening]="opening()"
        [durationMinutes]="window().durationMinutes"
        [disabled]="loading()"
      />
    } @else {
      <p class="mt-4 rounded-lg border border-red-200 bg-red-50 p-4 text-sm font-medium text-red-900" role="alert">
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
  readonly published = input(false);
  readonly reopening = input<RetakeWarning | null>(null);
  readonly closedWindow = input<ClosedWindow>();
  protected readonly replacement = replacementWindow(this.closedWindow);
  private readonly request = computed(() => ({ ...this.resetOptionsModel(), ...this.replacement.value() }));
  protected readonly warning = reopeningReview(this.reopening, this.request);
  protected readonly blocked = computed(() => this.published() || this.loading() ||
    (!!this.closedWindow() && !this.replacement.value()) || this.warning.blocked());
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
    if (this.blocked()) return;
    if (this.resetOptionsForm().invalid()) {
      this.resetOptionsForm().markAsTouched();
      return;
    }

    const confirmation = this.warning.confirmation();
    this.confirm.emit(confirmation ? { ...this.request(), ...confirmation } : this.request());
  }
}

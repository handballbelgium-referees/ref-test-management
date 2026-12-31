import { Component, computed, DOCUMENT, effect, inject, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import type { RetakeWarning } from '../../../../../services/ref-test-detail-operation-manager';
import { ClosedWindow, reopeningReview, Replacement, ReplacementWindow, replacementWindow } from '../reset-ref-test-dialog/reset-ref-test-dialog';

@Component({
  selector: 'app-revive-ref-test-dialog',
  imports: [TranslatePipe, Banner, Dialog, ReplacementWindow],
  templateUrl: './revive-ref-test-dialog.html',
})
export class ReviveRefTestDialog {
  private readonly features = inject(FeatureCapabilities);
  readonly invitationSent = input(false);
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  readonly reopening = input<RetakeWarning | null>(null);
  readonly closedWindow = input<ClosedWindow>();
  protected readonly replacement = replacementWindow(this.closedWindow);
  private readonly request = computed(() => this.replacement.value() ?? undefined);
  protected readonly warning = reopeningReview(this.reopening, this.request);
  protected readonly unavailable = computed(() => !this.features.has('Revive') || this.replacement.unavailable() ||
    (this.invitationSent() && !this.features.has('DispatchInvitations')));
  protected readonly blocked = computed(() => !this.show() || this.unavailable() || this.loading() ||
    (!!this.closedWindow() && !this.request()) || this.warning.blocked());
  protected readonly confirm = output<Replacement | undefined>();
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
  }

  protected onConfirm(): void {
    if (this.blocked()) return;
    const request = this.request();
    const confirmation = this.warning.confirmation();
    this.confirm.emit(request && confirmation ? { ...request, ...confirmation } : request);
  }
}

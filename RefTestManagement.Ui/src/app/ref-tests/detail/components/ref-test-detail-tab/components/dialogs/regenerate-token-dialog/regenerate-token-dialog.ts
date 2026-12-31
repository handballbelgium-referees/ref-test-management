import { Component, computed, DOCUMENT, effect, inject, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { FeatureCapabilities } from '../../../../../../../services/feature-capabilities';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';

@Component({
  selector: 'app-regenerate-token-dialog',
  imports: [TranslatePipe, Banner, Dialog],
  templateUrl: './regenerate-token-dialog.html',
})
export class RegenerateTokenDialog {
  private readonly features = inject(FeatureCapabilities);
  readonly invitationSent = input(false);
  protected readonly available = computed(() => this.features.has('RotateLink') &&
    (!this.invitationSent() || this.features.has('DispatchInvitations') && this.features.has('RequestInvitations')));
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  protected readonly confirm = output<void>();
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

  protected submit(): void {
    if (this.show() && this.available() && !this.loading()) this.confirm.emit();
  }
}

import { Component, DOCUMENT, effect, inject, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { Banner } from '../../../../../../../shared/components/banner/banner';
import { Dialog } from '../../../../../../../shared/components/dialog/dialog';
import { ClosedWindow, Replacement, ReplacementWindow, replacementWindow } from '../reset-ref-test-dialog/reset-ref-test-dialog';

@Component({
  selector: 'app-revive-ref-test-dialog',
  imports: [TranslatePipe, Banner, Dialog, ReplacementWindow],
  templateUrl: './revive-ref-test-dialog.html',
})
export class ReviveRefTestDialog {
  readonly loading = input.required<boolean>();
  readonly show = input.required<boolean>();
  readonly bannerManager = input.required<IsolatedBannerManager>();
  readonly closedWindow = input<ClosedWindow>();
  protected readonly replacement = replacementWindow(this.closedWindow);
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
    const replacement = this.replacement.value();
    if (this.loading() || (this.closedWindow() && !replacement)) return;
    this.confirm.emit(replacement ?? undefined);
  }
}

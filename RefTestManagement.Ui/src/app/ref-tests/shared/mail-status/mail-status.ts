import { Component, computed, input, signal } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';

@Component({
  selector: 'app-mail-status',
  imports: [TranslatePipe],
  templateUrl: './mail-status.html',
  host: { class: 'relative inline-flex shrink-0' },
})
export class MailStatus {
  readonly kind = input.required<'invitation' | 'result'>();
  readonly delivery = input<{ invitation: string; result: string } | null>();
  readonly sent = input.required<boolean>();
  protected readonly hint = signal(false);

  protected readonly state = computed(() => {
    const delivery = this.delivery();
    // Only legacy responses have no delivery metadata. A new send supersedes historical success.
    if (!delivery) return this.sent() ? 'sent' : 'unknown';
    switch (delivery[this.kind()]) {
      case 'accepted': return 'sent';
      case 'queued':
      case 'processing': return this.sent() ? 'resending' : 'pending';
      case 'failed': return 'failed';
      case 'cancelled': return 'cancelled';
      default: return 'unknown';
    }
  });

  protected showHint(event: MouseEvent): void {
    event.stopPropagation();
    (event.currentTarget as HTMLButtonElement).focus({ preventScroll: true });
    this.hint.set(true);
  }
}

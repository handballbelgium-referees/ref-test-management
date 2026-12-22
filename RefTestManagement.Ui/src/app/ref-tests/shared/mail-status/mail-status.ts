import { Component, computed, DestroyRef, ElementRef, inject, input, signal } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';

@Component({
  selector: 'app-mail-status',
  imports: [TranslatePipe],
  templateUrl: './mail-status.html',
  host: {
    class: 'relative inline-flex shrink-0',
    '(pointerenter)': 'hover($event, true)',
    '(pointerleave)': 'hover($event, false)',
    '(click)': '$event.stopPropagation()',
  },
})
export class MailStatus {
  readonly kind = input.required<'invitation' | 'result'>();
  readonly delivery = input<{ invitation: string; result: string } | null>();
  readonly sent = input.required<boolean>();
  private static active?: MailStatus;
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private hovered = false;
  private focused = false;
  protected readonly hint = signal(false);

  constructor() {
    inject(DestroyRef).onDestroy(() => this.dismiss());
  }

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
    this.open();
  }

  protected hover(event: PointerEvent, inside: boolean): void {
    if (event.pointerType === 'touch') return;
    this.hovered = inside;
    if (inside) this.open();
    else if (!this.focused) this.dismiss();
  }

  protected focusChanged(inside: boolean): void {
    this.focused = inside;
    if (inside) this.open();
    else if (!this.hovered) this.dismiss();
  }

  private open(): void {
    if (this.hint()) return;
    MailStatus.active?.dismiss();
    MailStatus.active = this;
    this.hint.set(true);
    // Capture Escape before a surrounding dialog handles it, even for mouse-only hover.
    this.host.ownerDocument.addEventListener('keydown', this.escape, true);
    this.host.ownerDocument.addEventListener('pointerdown', this.outside, true);
  }

  private readonly escape = (event: KeyboardEvent) => {
    if (event.key !== 'Escape') return;
    event.preventDefault();
    event.stopPropagation();
    this.dismiss();
  };

  private readonly outside = (event: PointerEvent) => {
    if (!event.composedPath().includes(this.host)) this.dismiss();
  };

  private dismiss(): void {
    if (MailStatus.active !== this) return;
    MailStatus.active = undefined;
    this.hint.set(false);
    this.host.ownerDocument.removeEventListener('keydown', this.escape, true);
    this.host.ownerDocument.removeEventListener('pointerdown', this.outside, true);
  }
}

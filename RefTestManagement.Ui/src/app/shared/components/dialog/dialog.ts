import { DOCUMENT } from '@angular/common';
import {
  AfterViewInit,
  Directive,
  ElementRef,
  HostBinding,
  HostListener,
  Inject,
  OnDestroy,
} from '@angular/core';

const focusableSelector = [
  'a[href]',
  'area[href]',
  'button:not([disabled])',
  'input:not([disabled])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[contenteditable="true"]',
  '[tabindex]:not([tabindex="-1"])',
].join(',');

let dialogId = 0;

type ScrollLock = { owners: Set<Dialog>; value: string; priority: string };
const locks = new WeakMap<Document, ScrollLock>();

@Directive({
  selector: '[appDialog]',
})
export class Dialog implements AfterViewInit, OnDestroy {
  @HostBinding('attr.role') protected readonly role = 'dialog';
  @HostBinding('attr.aria-modal') protected readonly modal = 'true';
  @HostBinding('attr.tabindex') protected readonly tabindex = '-1';

  private destroyed = false;
  private readonly previousFocus: HTMLElement | null;
  private readonly triggerParent: HTMLElement | null;
  private listActions?: HTMLElement | null;

  constructor(
    private readonly elementRef: ElementRef<HTMLElement>,
    @Inject(DOCUMENT) private readonly document: Document,
  ) {
    this.previousFocus =
      this.document.activeElement instanceof HTMLElement ? this.document.activeElement : null;
    this.triggerParent = this.previousFocus?.parentElement ?? null;
  }

  // The dialog element exists only while open. Its lifetime also covers forced
  // route destruction, when no component gets a chance to set show to false.
  ngAfterViewInit(): void {
    if (this.elementRef.nativeElement.closest('app-organizer')) {
      const style = this.document.body.style;
      const lock = locks.get(this.document) ?? {
        owners: new Set<Dialog>(), value: style.overflow, priority: style.getPropertyPriority('overflow'),
      };
      lock.owners.add(this);
      locks.set(this.document, lock);
      style.setProperty('overflow', 'hidden');
    }
    // Mobile list actions collapse as soon as they open a dialog. Remember the local
    // action bar, even when its menu item is already gone by the time the dialog mounts.
    this.listActions = this.elementRef.nativeElement.closest('app-list-ref-tests')
      ?.querySelector<HTMLElement>('app-ref-test-actions');
    const heading = this.elementRef.nativeElement.querySelector<HTMLElement>('h1, h2, h3');
    if (heading) {
      const id = heading.id || `dialog-title-${++dialogId}`;
      heading.id = id;
      this.elementRef.nativeElement.setAttribute('aria-labelledby', id);
    } else {
      this.elementRef.nativeElement.setAttribute('aria-label', 'Dialog');
    }

    queueMicrotask(() => {
      if (this.canFocus()) this.focusFirstElement();
    });
  }

  private canFocus(): boolean {
    const element = this.elementRef.nativeElement;
    const owners = locks.get(this.document)?.owners;
    return !this.destroyed && element.isConnected && !element.closest('[inert], [hidden]') &&
      (!owners || Array.from(owners).at(-1) === this);
  }

  static captureFocus(host: HTMLElement): (() => void) | undefined {
    const doc = host.ownerDocument;
    const dialog = Array.from(locks.get(doc)?.owners ?? []).at(-1);
    if (!dialog || !host.contains(dialog.elementRef.nativeElement)) return;
    const active = doc.activeElement;
    return () => {
      if (!dialog.canFocus() || (doc.activeElement !== doc.body && doc.activeElement !== active)) return;
      if (active instanceof HTMLElement && dialog.getFocusableElements().includes(active)) active.focus();
      else dialog.focusFirstElement();
    };
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    const lock = locks.get(this.document);
    if (lock?.owners.delete(this) && lock.owners.size === 0) {
      this.document.body.style.setProperty('overflow', lock.value, lock.priority);
      locks.delete(this.document);
    }
    const top = Array.from(lock?.owners ?? []).at(-1);
    const trigger = this.previousFocus;
    if (!trigger || (top && !top.elementRef.nativeElement.contains(trigger))) return;
    const active = this.document.activeElement;
    if (active && active !== this.document.body && active !== trigger &&
        !this.elementRef.nativeElement.contains(active)) return;

    if (trigger.isConnected && trigger !== this.document.body && !trigger.closest('[inert], [hidden]')) {
      trigger.focus();
      if (this.document.activeElement === trigger) return;
    }
    if (!lock || top) return;
    // A permission directive can recreate the trigger during revalidation.
    // Only restore an unambiguous replacement in the same live container.
    const parent = this.triggerParent;
    if (!trigger.isConnected && parent?.isConnected && !parent.closest('[inert], [hidden]')) {
      const label = (el: HTMLElement) => el.getAttribute('aria-label') ?? el.textContent.trim();
      const matches = Array.from(parent.querySelectorAll<HTMLElement>('button:not([disabled])'))
        .filter(el => el.getClientRects().length && label(el) === label(trigger));
      if (matches.length === 1) {
        matches[0].focus();
        return;
      }
    }
    const actions = this.listActions;
    if (!actions?.isConnected || actions.closest('[inert], [hidden]')) return;
    const toggle = actions.querySelector<HTMLElement>('button[aria-expanded]:not([disabled])');
    if (toggle?.getClientRects().length) {
      toggle.focus();
      return;
    }
    // After rotation to desktop the menu and its opener may both be gone.
    // Return to the visible list heading instead of guessing at a different action.
    const heading = actions.closest('app-list-ref-tests')?.querySelector('h1');
    if (heading?.getClientRects().length) {
      heading.tabIndex = -1;
      heading.focus();
    }
  }

  @HostListener('keydown', ['$event'])
  protected onKeydown(event: KeyboardEvent): void {
    if (event.defaultPrevented || !this.canFocus()) return;
    if (event.key === 'Escape') {
      event.preventDefault();
      this.elementRef.nativeElement.parentElement?.click();
      return;
    }

    if (event.key !== 'Tab') return;

    const focusable = this.getFocusableElements();
    if (focusable.length === 0) {
      event.preventDefault();
      this.elementRef.nativeElement.focus();
      return;
    }

    const first = focusable[0];
    const last = focusable[focusable.length - 1];
    const active = this.document.activeElement;

    if (event.shiftKey && (active === first || active === this.elementRef.nativeElement)) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && active === last) {
      event.preventDefault();
      first.focus();
    }
  }

  private focusFirstElement(): void {
    const first = this.getFocusableElements()[0];
    (first ?? this.elementRef.nativeElement).focus();
  }

  private getFocusableElements(): HTMLElement[] {
    return Array.from(
      this.elementRef.nativeElement.querySelectorAll<HTMLElement>(focusableSelector),
    ).filter((element) => element.getClientRects().length > 0);
  }
}

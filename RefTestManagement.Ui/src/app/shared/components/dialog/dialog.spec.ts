import { Component, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Dialog } from './dialog';

@Component({
  imports: [Dialog],
  template: `
    <button #trigger type="button" (click)="open.set(true)">Open</button>
    @if (open()) {
      <div class="backdrop" (click)="open.set(false)">
        <div appDialog>
          <h2>Test dialog</h2>
          <button type="button">First</button>
          <button type="button">Last</button>
        </div>
      </div>
    }
  `,
})
class DialogHost {
  open = signal(false);
}

describe('Dialog', () => {
  let fixture: ComponentFixture<DialogHost>;
  let getClientRects: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    TestBed.configureTestingModule({});
    fixture = TestBed.createComponent(DialogHost);
    fixture.detectChanges();
    (fixture.nativeElement.querySelector('button') as HTMLButtonElement).focus();

    getClientRects = vi
      .spyOn(HTMLElement.prototype, 'getClientRects')
      .mockImplementation(() => ({ length: 1 }) as DOMRectList);
    fixture.componentInstance.open.set(true);
    fixture.detectChanges();
  });

  afterEach(() => {
    fixture.destroy();
    getClientRects.mockRestore();
  });

  it('provides modal semantics and focuses the first control', async () => {
    await new Promise<void>((resolve) => queueMicrotask(resolve));

    const dialog = fixture.nativeElement.querySelector('[appDialog]') as HTMLElement;
    expect(dialog.getAttribute('role')).toBe('dialog');
    expect(dialog.getAttribute('aria-modal')).toBe('true');
    expect(dialog.getAttribute('aria-labelledby')).toBeTruthy();
    expect(document.activeElement).toBe(dialog.querySelector('button'));
  });

  it('traps reverse tabbing and restores focus after Escape closes', async () => {
    await new Promise<void>((resolve) => queueMicrotask(resolve));

    const dialog = fixture.nativeElement.querySelector('[appDialog]') as HTMLElement;
    const buttons = dialog.querySelectorAll('button');
    buttons[0].focus();
    dialog.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'Tab', shiftKey: true, bubbles: true }),
    );

    expect(document.activeElement).toBe(buttons[1]);

    dialog.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();

    expect(fixture.componentInstance.open()).toBe(false);
    expect(document.activeElement).toBe(fixture.nativeElement.querySelector('button'));
  });
});

it('keeps the original scroll style through out-of-order organizer teardown', () => {
  const host = document.createElement('app-organizer');
  document.body.append(host);
  document.body.style.setProperty('overflow', 'auto', 'important');
  const open = () => {
    const view = TestBed.createComponent(DialogHost);
    host.append(view.nativeElement);
    view.componentInstance.open.set(true);
    view.detectChanges();
    return view;
  };
  try {
    const first = open();
    const last = open();
    first.destroy();
    expect(document.body.style.overflow).toBe('hidden');
    const restore = Dialog.captureFocus(host);
    last.destroy();
    restore?.();
    expect(document.body.style.overflow).toBe('auto');
    expect(document.body.style.getPropertyPriority('overflow')).toBe('important');
  } finally {
    host.remove();
    document.body.style.removeProperty('overflow');
  }
});

it('returns to the visible action menu if its opener disappears without overriding another focus choice', () => {
  const host = document.createElement('app-organizer');
  const list = document.createElement('app-list-ref-tests');
  const actions = document.createElement('app-ref-test-actions');
  const menu = document.createElement('button');
  menu.setAttribute('aria-expanded', 'false');
  const outside = document.createElement('button');
  const rects = vi.spyOn(menu, 'getClientRects').mockReturnValue({ length: 1 } as DOMRectList);
  actions.append(menu);
  list.append(actions, outside);
  host.append(list);
  document.body.append(host);
  try {
    for (const move of [false, true]) {
      const fixture = TestBed.createComponent(DialogHost);
      list.append(fixture.nativeElement);
      fixture.detectChanges();
      const trigger: HTMLButtonElement = fixture.nativeElement.querySelector('button');
      trigger.focus();
      fixture.componentInstance.open.set(true);
      fixture.detectChanges();
      trigger.remove();
      if (move) outside.focus();
      fixture.destroy();
      expect(document.activeElement).toBe(move ? outside : menu);
    }
  } finally {
    rects.mockRestore();
    host.remove();
  }
});

import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { form } from '@angular/forms/signals';
import { provideTranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { RefTestUserListItem } from './ref-test-user-list-item';

describe('RefTestUserListItem', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [RefTestUserListItem], providers: [provideTranslateService()],
    });
  });

  function render(prefix?: string) {
    const contacts = signal([{ firstName: 'Test', lastName: 'Fixture', email: 'test@example.invalid' }]);
    const fields = TestBed.runInInjectionContext(() => form(contacts));
    const fixture = TestBed.createComponent(RefTestUserListItem);
    fixture.componentRef.setInput('userFormControl', fields[0]);
    fixture.componentRef.setInput('index', 0);
    if (prefix) {
      fixture.componentRef.setInput('idPrefix', prefix);
      fixture.componentRef.setInput('showRemove', false);
      fixture.componentRef.setInput('errors', { email: 'roster.invalidEmail' });
    }
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement, contacts };
  }

  it('preserves the manual editor IDs, editable fields and remove button', () => {
    const { fixture, host, contacts } = render();
    for (const field of ['firstName', 'lastName', 'email']) {
      const fieldId = field + '-0';
      expect(host.querySelector('label[for="' + fieldId + '"]')).toBeTruthy();
      expect(host.querySelector('#' + fieldId)).toBeTruthy();
    }
    const input = host.querySelector<HTMLInputElement>('#firstName-0')!;
    input.value = 'Corrected';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    expect(contacts()[0].firstName).toBe('Corrected');
    const remove = vi.fn();
    fixture.componentInstance['remove'].subscribe(remove);
    const button = host.querySelector('button')!;
    expect(button.getAttribute('aria-label')).toContain('1');
    button.click();
    expect(remove).toHaveBeenCalledOnce();
  });

  it('scopes labels, inputs and error text to each preview instance', () => {
    const { host: manual } = render();
    const { host: other } = render('other');
    const { fixture, host } = render('preview');
    const ids = [manual, other, host].flatMap(root => Array.from(root.querySelectorAll('[id]'), node => node.id));
    expect(new Set(ids).size).toBe(ids.length);
    expect(host.querySelector('#preview-email-label-0')?.getAttribute('for')).toBe('preview-email-0');
    expect(host.querySelector('button')).toBeNull();
    const email = host.querySelector('#preview-email-0')!;
    expect(email.getAttribute('aria-invalid')).toBe('true');
    expect(email.getAttribute('aria-describedby')).toBe('preview-email-error-0');
    expect(host.querySelector('#preview-email-error-0')?.textContent).toContain('roster.invalidEmail');
    fixture.componentRef.setInput('errors', {});
    fixture.detectChanges();
    expect(email.hasAttribute('aria-describedby')).toBe(false);
    expect(host.querySelector('#preview-email-error-0')).toBeNull();
  });
});

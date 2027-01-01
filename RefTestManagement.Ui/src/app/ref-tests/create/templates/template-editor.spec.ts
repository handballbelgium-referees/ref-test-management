import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it } from 'vitest';
import { TemplateEditor } from './template-editor';

describe('TemplateEditor', () => {
  it('accepts a neutral name and displays the setup as read-only without any participant inputs', () => {
    TestBed.configureTestingModule({ imports: [TemplateEditor], providers: [provideTranslateService()] });
    const fixture = TestBed.createComponent(TemplateEditor);
    fixture.componentRef.setInput('name', '');
    fixture.componentRef.setInput('source', null);
    fixture.componentRef.setInput('configuration', {
      selection: 'SHARED_RANDOM', maxTimeInMinutes: 60, numberOfQuestions: 30,
      invitationMode: 'DISABLED', sendAutomatedResults: false,
    });
    fixture.componentRef.setInput('busy', false);
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.querySelectorAll('input, textarea, select')).toHaveLength(1);
    const input = element.querySelector<HTMLInputElement>('#template-name')!;
    expect(input.maxLength).toBe(100);
    expect(input.labels?.[0].textContent).toContain('templates.name');
    expect(element.textContent).toContain('templates.exclusions');
    input.value = 'Autumn';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(fixture.componentInstance.name()).toBe('Autumn');
    expect(element.textContent).toContain('Autumn');
    fixture.componentRef.setInput('busy', true);
    fixture.detectChanges();
    expect(input.disabled).toBe(true);
  });
});

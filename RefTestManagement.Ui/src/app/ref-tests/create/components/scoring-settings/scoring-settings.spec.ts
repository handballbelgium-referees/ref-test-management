import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it } from 'vitest';
import { editableScoring, newScoringDraft, validScoring } from '../../scoring-draft';
import { ScoringSettings } from './scoring-settings';

const defaults = {
  passingPercentage: 80, correct: 1, inCorrect: -1, notAnswered: 0,
  negativeScore: false, penalizeGuessingStrategy: false,
};

describe('ScoringSettings', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [ScoringSettings],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
  });

  async function render(canOverride = false) {
    const fixture = TestBed.createComponent(ScoringSettings);
    fixture.componentRef.setInput('draft', newScoringDraft(defaults));
    fixture.componentRef.setInput('canOverride', canOverride);
    fixture.componentInstance.draftChange.subscribe(draft => fixture.componentRef.setInput('draft', draft));
    await fixture.whenStable();
    const element = fixture.nativeElement as HTMLElement;
    const field = (name: string) => element.querySelector<HTMLInputElement | HTMLSelectElement>('[name=' + name + ']')!;
    const toggle = async (name: string) => {
      field(name).click();
      await fixture.whenStable();
    };
    const set = async (name: string, value: string) => {
      const control = field(name);
      control.value = value;
      control.dispatchEvent(new Event(control.tagName === 'SELECT' ? 'change' : 'input'));
      await fixture.whenStable();
    };
    return { fixture, element, field, toggle, set, draft: fixture.componentInstance.draft };
  }

  it('lets ordinary creators review all six defaults and their freeze point without edit controls', async () => {
    const { element } = await render();
    expect(element.querySelector('input, button, select')).toBeNull();
    expect(element.textContent).toContain('scoring.defaults');
    expect(element.textContent).toContain('scoring.freeze');
    expect(Array.from(element.querySelectorAll('dd'), value => value.textContent.trim()))
      .toEqual(['80%', '+1', '-1', '0', 'scoring.no', 'scoring.no']);
  });

  it('edits five labeled settings, preserves zero and false and restores the original defaults', async () => {
    const { fixture, element, toggle, field, set, draft } = await render(true);
    await toggle('scoringCustom');
    expect(draft()?.override).toStrictEqual(editableScoring(defaults));
    expect(element.querySelector('[name=correct]')).toBeNull();
    for (const control of element.querySelectorAll<HTMLInputElement | HTMLSelectElement>('input, select')) {
      expect(control.labels?.length).toBe(1);
    }
    await set('passingPercentage', '0');
    await set('inCorrect', '0');
    await set('notAnswered', '-1');
    await toggle('penalizeGuessingStrategy');
    expect(draft()?.override).toStrictEqual({
      passingPercentage: 0, inCorrect: 0, notAnswered: -1, negativeScore: false, penalizeGuessingStrategy: true,
    });
    expect(validScoring(draft())).toBe(true);
    element.querySelector('button')!.click();
    await fixture.whenStable();
    expect(draft()).toEqual(newScoringDraft(defaults));
    expect(field('passingPercentage')).toBeNull();
    expect(element.ownerDocument.activeElement).toBe(field('scoringCustom'));
  });

  it('associates invalid values and combinations with their live error messages', async () => {
    const { element, field, set, toggle, draft } = await render(true);
    await toggle('scoringCustom');
    await set('passingPercentage', '');
    await set('inCorrect', '0');
    await toggle('negativeScore');
    expect(validScoring(draft())).toBe(false);
    for (const name of ['passingPercentage', 'penalizeGuessingStrategy', 'negativeScore']) {
      expect(field(name).getAttribute('aria-invalid')).toBe('true');
      const id = field(name).getAttribute('aria-describedby');
      expect(element.querySelector('[aria-live="polite"] #' + id)).not.toBeNull();
    }
    await set('passingPercentage', '100');
    await toggle('penalizeGuessingStrategy');
    await toggle('negativeScore');
    expect(element.querySelector('[aria-invalid=true]')).toBeNull();
    expect(validScoring(draft())).toBe(true);
  });

  it('shows the reviewed override without controls even when the creator can edit', async () => {
    const { fixture, element, set, toggle } = await render(true);
    await toggle('scoringCustom');
    await set('passingPercentage', '55');
    fixture.componentRef.setInput('readOnly', true);
    await fixture.whenStable();
    expect(element.querySelector('input, select, button')).toBeNull();
    expect(element.textContent).toContain('55%');
    expect(element.textContent).toContain('scoring.override');
  });

  it('shows inherited upgrade rules prospectively and never falls back to deployment settings', async () => {
    const fixture = TestBed.createComponent(ScoringSettings);
    fixture.componentRef.setInput('readOnly', true);
    fixture.componentRef.setInput('policy', {
      ...defaults, passingPercentage: 65, origin: 'UPGRADE', version: 1, frozenAtUtc: '2026-12-01T10:00:00Z',
    });
    await fixture.whenStable();
    const element = fixture.nativeElement as HTMLElement;
    expect(element.textContent).toContain('scoring.upgrade');
    expect(element.textContent).toContain('scoring.inherited');
    expect(element.textContent).toContain('65%');
    expect(element.querySelector('input, select, button')).toBeNull();
    fixture.componentRef.setInput('policy', null);
    await fixture.whenStable();
    expect(element.textContent).toContain('scoring.unavailable');
    expect(element.textContent).not.toContain('65%');
  });
});

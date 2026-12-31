import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import type { PublicationMode } from '../../../../../../graphql/generated';
import { newPublicationDraft, PublicationDraft } from '../../publication-draft';
import { PublicationSettings } from './publication-settings';

describe('PublicationSettings', () => {
  async function render(inSession: boolean, canOverride = true) {
    TestBed.configureTestingModule({
      imports: [PublicationSettings],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });
    TestBed.inject(TranslateService).use('en');
    const fixture = TestBed.createComponent(PublicationSettings);
    fixture.componentRef.setInput('draft', newPublicationDraft({
      score: 'IMMEDIATE', review: inSession ? 'SESSION_CLOSE' : 'MANUAL', revision: 1,
      scoreModes: inSession ? ['IMMEDIATE', 'MANUAL', 'SESSION_CLOSE'] : ['IMMEDIATE', 'MANUAL'],
      reviewModes: inSession ? ['MANUAL', 'SESSION_CLOSE'] : ['IMMEDIATE', 'MANUAL'],
    }, inSession));
    fixture.componentRef.setInput('canOverride', canOverride);
    const changed = vi.fn((draft: PublicationDraft) => fixture.componentRef.setInput('draft', draft));
    fixture.componentInstance.draftChange.subscribe(changed);
    await fixture.whenStable();
    const element = fixture.nativeElement as HTMLElement;
    const [score, review] = element.querySelectorAll('select');
    async function select(field: HTMLSelectElement, value: PublicationMode) {
      field.value = value;
      field.dispatchEvent(new Event('change'));
      await fixture.whenStable();
    }
    return { fixture, element, changed, score, review, select };
  }

  it('uses labelled native selects and disables standalone combinations that disclose answers first', async () => {
    const { score, review, select, changed, element } = await render(false);
    expect(score.labels[0].textContent).toContain('publicationPanel.score');
    expect(review.labels[0].textContent).toContain('publicationCreation.review');
    expect(score.getAttribute('aria-describedby')).toContain('publication-order');
    expect(element.textContent).toContain('publicationCreation.standalone');
    expect(score.options[2].disabled).toBe(true);
    expect(review.options[2].disabled).toBe(true);
    expect(review.value).toBe('MANUAL');
    score.focus();
    await select(score, 'MANUAL');
    expect(document.activeElement).toBe(score);
    expect(review.options[0].disabled).toBe(true);
    await select(score, 'IMMEDIATE');
    expect(changed.mock.lastCall?.[0].override).toBeNull();
    await select(review, 'IMMEDIATE');
    expect(score.options[1].disabled).toBe(true);
    expect(changed.mock.lastCall?.[0].override).toEqual({ score: 'IMMEDIATE', review: 'IMMEDIATE' });
  });

  it('disallows immediate session answers and explains a manual score that is still pending at close', async () => {
    const { score, review, select, changed, element, fixture } = await render(true);
    expect(review.value).toBe('SESSION_CLOSE');
    expect(review.options[0].disabled).toBe(true);
    await select(score, 'MANUAL');
    expect(element.textContent).toContain('publicationCreation.afterScore');
    await select(review, 'MANUAL');
    expect(element.textContent).toContain('publicationCreation.session');
    expect(changed.mock.lastCall?.[0].override).toEqual({ score: 'MANUAL', review: 'MANUAL' });
    fixture.componentRef.setInput('readOnly', true);
    await fixture.whenStable();
    expect(element.querySelector('select')).toBeNull();
    expect(element.textContent).toContain('publicationCreation.custom');
  });

  it('shows only read-only defaults or inherited settings without exposing controls', async () => {
    const { element, fixture, changed } = await render(true, false);
    expect(element.querySelector('select')).toBeNull();
    expect(element.textContent).toContain('publicationCreation.defaults');
    fixture.componentRef.setInput('canOverride', true);
    fixture.componentRef.setInput('policy', { score: 'SESSION_CLOSE', review: 'MANUAL' });
    await fixture.whenStable();
    expect(element.querySelector('select')).toBeNull();
    expect(element.textContent).toContain('publicationCreation.inherited');
    expect(element.textContent).not.toContain('publicationCreation.IMMEDIATE');
    expect(changed).not.toHaveBeenCalled();
  });
});

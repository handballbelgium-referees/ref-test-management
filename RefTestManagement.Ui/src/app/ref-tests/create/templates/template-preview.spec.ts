import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it } from 'vitest';
import type { ExamConfiguration } from '../exam-configuration-draft';
import { TemplatePreview } from './template-preview';

describe('TemplatePreview', () => {
  function render() {
    TestBed.configureTestingModule({ imports: [TemplatePreview], providers: [provideTranslateService()] });
    const fixture = TestBed.createComponent(TemplatePreview);
    return { fixture, element: fixture.nativeElement as HTMLElement };
  }

  it('distinguishes hidden settings from inheritance without displaying protected values', () => {
    const { fixture, element } = render();
    fixture.componentRef.setInput('source', {
      name: 'Spring', numberOfQuestions: 20, maxTimeInMinutes: 45, selection: null,
      specificQuestionNumbers: null, invitationMode: null, sendAutomatedResults: null,
      scoringOverride: null, inheritScoring: false, publicationOverride: null, inheritPublication: true,
    });
    fixture.detectChanges();
    expect(element.textContent).toContain('templates.restricted');
    expect(element.textContent).toContain('templates.inherited');
    expect(element.textContent).not.toContain('templates.numbers');
    expect(element.textContent).not.toContain('templates.changed');
    expect(element.textContent).not.toContain('common.no');
  });

  it('compares the old name, question order, timing, scoring and release choices with the proposed setup', () => {
    const { fixture, element } = render();
    const proposed: ExamConfiguration = {
      selection: 'FIXED', specificQuestionNumbers: ['02.B', '01-A'], numberOfQuestions: 2, maxTimeInMinutes: 60,
      invitationMode: 'SCHEDULED', sendAutomatedResults: false,
      scoringOverride: {
        passingPercentage: 85, inCorrect: -1, notAnswered: 0, negativeScore: true, penalizeGuessingStrategy: true,
      },
      publicationOverride: { score: 'IMMEDIATE', review: 'MANUAL' },
    };
    fixture.componentRef.setInput('source', {
      ...proposed, name: 'Spring', specificQuestionNumbers: ['01-A', '02.B'], invitationMode: 'AT_OPENING',
      scoringOverride: null, inheritScoring: true, publicationOverride: null, inheritPublication: true,
    });
    fixture.componentRef.setInput('name', 'Autumn');
    fixture.componentRef.setInput('proposed', proposed);
    fixture.detectChanges();
    const text = element.textContent;
    for (const value of ['Spring', 'Autumn', '01-A, 02.B', '02.B, 01-A', 'templates.changed', '85',
        'examSchedule.AT_OPENING', 'examSchedule.SCHEDULED', 'publicationPanel.mode.MANUAL']) {
      expect(text).toContain(value);
    }
    const duration = [...element.querySelectorAll('dt')].find(label => label.textContent?.includes('templates.duration'));
    expect(duration?.textContent).not.toContain('templates.changed');
  });
});

import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, expect, it, vi } from 'vitest';
import { UpdateConfigurationDialog } from './update-configuration-dialog';

afterEach(() => {
  TestBed.resetTestingModule();
  document.body.style.overflow = '';
});

it('requires a choice after the last removal and locks the count in keep mode', () => {
  TestBed.configureTestingModule({ providers: [provideTranslateService()] })
    .overrideComponent(UpdateConfigurationDialog, { set: { imports: [], template: '' } });
  const fixture = TestBed.createComponent(UpdateConfigurationDialog);
  fixture.componentRef.setInput('initialData', {
    id: 'test', title: { id: 't', value: 'Training' }, numberOfQuestions: 1,
    maxTimeInMinutes: 30, questions: [{ number: '1', phrase: { en: 'Test' } }],
  });
  fixture.componentRef.setInput('show', true);
  fixture.componentRef.setInput('loading', false);
  fixture.detectChanges();
  const dialog = fixture.componentInstance;
  const emit = vi.fn();
  dialog['confirm'].subscribe(emit);
  expect(dialog['configurationForm'].numberOfQuestions().disabled()).toBe(true);
  dialog['choose']('specific');
  dialog['onQuestionRemove']('1');
  dialog['onConfirm']();
  expect(emit).not.toHaveBeenCalled();
  dialog['choose']('keep');
  dialog['onConfirm']();
  expect(emit).toHaveBeenCalledWith(expect.objectContaining({
    numberOfQuestions: 1, randomQuestions: false, specificQuestionNumbers: undefined,
  }));
  const minutes = dialog['configurationForm'].maxTimeInMinutes;
  for (const value of [1441, 1.5, 1440]) {
    minutes().value.set(value);
    expect(minutes().valid()).toBe(value === 1440);
  }
  dialog['choose']('random');
  expect(dialog['configurationForm'].numberOfQuestions().disabled()).toBe(false);
});

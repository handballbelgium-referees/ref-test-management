import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, expect, it, vi } from 'vitest';
import { ResolveTitleMatchGQL } from '../../../../../../../../../graphql/generated';
import { UpdateConfigurationDialog } from './update-configuration-dialog';

afterEach(() => {
  TestBed.resetTestingModule();
  document.body.style.overflow = '';
});

it('requires a choice after the last removal and locks the count in keep mode', () => {
  TestBed.configureTestingModule({ providers: [provideTranslateService(), { provide: ResolveTitleMatchGQL, useValue: { fetch: vi.fn() } }] })
    .overrideComponent(UpdateConfigurationDialog, { set: { imports: [], template: '' } });
  const fixture = TestBed.createComponent(UpdateConfigurationDialog);
  fixture.componentRef.setInput('initialData', {
    id: 'test', editRevision: '1', status: 'PENDING', title: { id: 't', value: 'Training' }, numberOfQuestions: 1,
    maxTimeInMinutes: 30, questions: [{ number: '1', phrase: { en: 'Test' } }],
  });
  fixture.componentRef.setInput('allowed', true);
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

it('keeps question changes together and requires review of conflicts before a deliberate save', () => {
  TestBed.configureTestingModule({ providers: [provideTranslateService(), { provide: ResolveTitleMatchGQL, useValue: { fetch: vi.fn() } }] })
    .overrideComponent(UpdateConfigurationDialog, { set: { imports: [], template: '' } });
  const fixture = TestBed.createComponent(UpdateConfigurationDialog);
  const initial = {
    id: 'one', editRevision: '1', status: 'PENDING', title: { id: 'A', value: 'A' },
    numberOfQuestions: 1, maxTimeInMinutes: 30, questions: [{ number: '1', phrase: {} }],
  };
  const set = (key: string, value: unknown) => {
    fixture.componentRef.setInput(key, value);
    fixture.detectChanges();
  };
  fixture.componentRef.setInput('show', true);
  fixture.componentRef.setInput('loading', false);
  fixture.componentRef.setInput('allowed', true);
  set('initialData', initial);
  const dialog = fixture.componentInstance;
  const emit = vi.fn();
  dialog['confirm'].subscribe(emit);
  dialog['configurationForm'].maxTimeInMinutes().value.set(45);
  const changed = { ...initial, editRevision: '2', maxTimeInMinutes: 45,
    numberOfQuestions: 2, questions: [...initial.questions, { number: '2', phrase: {} }] };
  set('initialData', changed);
  expect(dialog['canSave']()).toBe(true);
  expect(dialog['selectedQuestions']()).toHaveLength(2);
  dialog['choose']('specific');
  dialog['onQuestionRemove']('2');
  set('initialData', { ...changed, editRevision: '3', questions: [{ number: '3' }, { number: '4' }] });
  dialog['onConfirm']();
  expect(emit).not.toHaveBeenCalled();
  expect(dialog['selectedQuestions']()).toHaveLength(1);
  dialog['edit'].reload();
  expect(dialog['selectedQuestions']().map(q => q.number)).toEqual(['3', '4']);
  for (const flag of ['refreshing', 'failed', 'loading', 'allowed']) {
    set(flag, flag !== 'allowed');
    dialog['onConfirm']();
    set(flag, flag === 'allowed');
  }
  expect(emit).not.toHaveBeenCalled();
  dialog['onConfirm']();
  expect(emit).toHaveBeenCalledWith(expect.objectContaining({ expectedRevision: '3', numberOfQuestions: 2 }));
  set('initialData', { ...changed, editRevision: '4', status: 'IN_PROGRESS' });
  expect(dialog['canSave']()).toBe(false);
});

import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import type { ConfigurationAccess, ExamConfiguration } from '../exam-configuration-draft';
import { TemplateData, TemplateError, type TemplatePreview } from './template-data';
import { TemplateLibrary } from './template-library';

const item = { id: 'template', version: '2', name: 'Spring' };
const configuration: ExamConfiguration = {
  selection: 'SHARED_RANDOM', numberOfQuestions: 20, maxTimeInMinutes: 45,
  invitationMode: 'AS_SOON_AS_ELIGIBLE', sendAutomatedResults: false,
};
const source = {
  ...item, ...configuration, numberOfQuestions: 10, scoringOverride: null, inheritScoring: true,
  publicationOverride: null, inheritPublication: true, problems: [],
};
const receipt = { id: item.id, version: '3' };

async function setup(edit = true, marker = 'creation-marker', inSession = false) {
  const accessKey = signal('staff');
  const list = vi.fn().mockResolvedValue({ items: [item], hasMore: true });
  const preview = vi.fn().mockResolvedValue(source);
  const create = vi.fn().mockResolvedValue(receipt);
  const update = vi.fn().mockResolvedValue(receipt);
  const retire = vi.fn().mockResolvedValue(receipt);
  const close = vi.fn();
  const data = { accessKey, canView: () => true, canEdit: () => edit, list, preview, create, update, retire, close };
  TestBed.configureTestingModule({
    imports: [TemplateLibrary],
    providers: [provideTranslateService()],
  }).overrideComponent(TemplateLibrary, { set: { providers: [{ provide: TemplateData, useValue: data }] } });
  const fixture = TestBed.createComponent(TemplateLibrary);
  fixture.componentRef.setInput('inSession', inSession);
  fixture.componentRef.setInput('marker', marker);
  fixture.componentRef.setInput('configuration', marker ? configuration : null);
  const closed = vi.fn();
  fixture.componentInstance.closed.subscribe(closed);
  const element = fixture.nativeElement as HTMLElement;
  const button = (action: string) => element.querySelector<HTMLButtonElement>('[data-action="' + action + '"]');
  async function settle() {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }
  async function click(action: string) {
    button(action)!.click();
    await settle();
  }
  function change(selector: string, value: string) {
    const input = element.querySelector<HTMLInputElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }
  function escape() {
    const event = new Event('cancel', { cancelable: true });
    element.querySelector('dialog')!.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
  }
  await settle();
  return { ...data, fixture, element, button, click, change, escape, settle, closed };
}

const access: ConfigurationAccess = {
  fixed: true, individual: true, invitations: true, customWindows: true, results: true, scoring: true, publication: true,
};
const saved: TemplatePreview = {
  ...source, specificQuestionNumbers: null,
  defaults: {
    marker: 'creation-marker', validitySeconds: 86400,
    scoring: {
      passingPercentage: 81, correct: 1, inCorrect: -1, notAnswered: 0, negativeScore: false,
      penalizeGuessingStrategy: true,
    },
    publication: {
      revision: 1, score: 'IMMEDIATE', review: 'MANUAL',
      scoreModes: ['IMMEDIATE', 'MANUAL'], reviewModes: ['MANUAL'],
    },
  },
};

async function application(template: TemplatePreview = saved, inSession = false) {
  const harness = await setup(false, 'creation-marker', inSession);
  const revision = signal(1);
  const applied = vi.fn();
  const refresh = vi.fn();
  harness.fixture.componentRef.setInput('access', access);
  harness.fixture.componentRef.setInput('participants', 3);
  harness.fixture.componentRef.setInput('draftRevision', revision);
  harness.fixture.componentInstance.applied.subscribe(applied);
  harness.fixture.componentInstance.refreshDefaults.subscribe(refresh);
  harness.preview.mockResolvedValue(template);
  await harness.settle();
  return { ...harness, revision, applied, refresh };
}

describe('Applying a template', () => {
  it.each([false, true])('shows inherited values and rechecks once before replacing (session %s)', async inSession => {
    const { click, button, element, preview, applied, create, update, settle } = await application(saved, inSession);
    await click('preview');
    expect(element.textContent).toContain('templates.apply.warning');
    expect(element.textContent).toContain('templates.inherited');
    expect(element.textContent).toContain('81');
    expect(element.textContent).toContain('publicationPanel.mode.MANUAL');
    expect(element.textContent).toContain('templates.changed');
    expect(button('update')).toBeNull();
    expect(applied).not.toHaveBeenCalled();
    button('apply')!.click();
    button('apply')!.click();
    await settle();
    expect(preview).toHaveBeenCalledTimes(2);
    expect(preview).toHaveBeenLastCalledWith(inSession, saved);
    expect(applied).toHaveBeenCalledExactlyOnceWith({ revision: 1, source: saved, resets: [] });
    expect(create).not.toHaveBeenCalled();
    expect(update).not.toHaveBeenCalled();
  });

  it('retains the unresolved number and shows the new timing requirements without resetting the fixed set', async () => {
    const template: TemplatePreview = {
      ...saved, selection: 'FIXED', numberOfQuestions: 2, specificQuestionNumbers: ['1.a', '002'],
      invitationMode: 'SCHEDULED', problems: [{ field: 'questions', code: 'REFTEST_QUESTIONS_MISSING', position: 1 }],
    };
    const { click, applied, element } = await application(template);
    await click('preview');
    expect(element.querySelector('[data-reset]')).toBeNull();
    expect(element.textContent).toContain('templates.apply.SCHEDULED');
    expect(element.textContent).toContain('templates.apply.fixMissing');
    expect(element.textContent).toContain('002');
    await click('apply');
    expect(applied).toHaveBeenCalledWith({ revision: 1, source: template, resets: [] });
  });

  it('requires every correction and forgets the choices on cancellation', async () => {
    const template: TemplatePreview = {
      ...saved, selection: null, invitationMode: null, sendAutomatedResults: null, inheritScoring: false,
      inheritPublication: false, publicationOverride: { score: 'IMMEDIATE', review: 'SESSION_CLOSE' },
      problems: [
        { field: 'questions', code: 'TEMPLATE_FORBIDDEN', position: null },
        { field: 'publication', code: 'REFTEST_PUBLICATION_INVALID', position: null },
      ],
    };
    const { click, button, applied, fixture, element, preview } = await application(template);
    const fields = ['questions', 'invitations', 'results', 'scoring', 'publication'];
    const checkbox = (field: string) => element.querySelector<HTMLInputElement>('[data-reset="' + field + '"]')!;
    await click('preview');
    expect(button('apply')?.disabled).toBe(true);
    checkbox('questions').click();
    await click('cancel');
    expect(applied).not.toHaveBeenCalled();
    await click('preview');
    for (const field of fields) {
      expect(button('apply')?.disabled).toBe(true);
      expect(checkbox(field).checked).toBe(false);
      await fixture.componentInstance['apply']();
      expect(preview).toHaveBeenCalledTimes(2);
      checkbox(field).click();
      fixture.detectChanges();
    }
    await click('apply');
    expect(applied).toHaveBeenCalledExactlyOnceWith({ revision: 1, source: template, resets: fields });
  });

  it('requires renewed review after a late import overtakes the initial preview', async () => {
    const { button, element, revision, applied, settle } = await application();
    button('preview')!.click();
    revision.set(2);
    await settle();
    expect(element.textContent).toContain('templates.apply.stale');
    expect(button('apply')).toBeNull();
    expect(applied).not.toHaveBeenCalled();
  });

  it.each(['edit', 'access', 'version', 'changed', 'defaults', 'error'])(
    'leaves the parent untouched if the final check fails (%s)', async cause => {
      const { preview, fixture, click, button, revision, applied, settle, refresh } = await application();
      await click('preview');
      if (cause === 'version') preview.mockResolvedValueOnce({ ...saved, version: '4' });
      if (cause === 'changed') preview.mockResolvedValueOnce({ ...saved, numberOfQuestions: 18 });
      if (cause === 'error') preview.mockRejectedValueOnce(new TemplateError('TEMPLATE_UNAVAILABLE'));
      if (cause === 'defaults') preview.mockResolvedValueOnce({ ...saved, defaults: { ...saved.defaults, marker: 'new' } });
      button('apply')!.click();
      if (cause === 'edit') revision.set(2);
      if (cause === 'access') fixture.componentRef.setInput('access', { ...access, scoring: false });
      await settle();
      expect(applied).not.toHaveBeenCalled();
      expect(preview).toHaveBeenCalledTimes(2);
      expect(refresh).toHaveBeenCalledTimes(cause === 'defaults' ? 1 : 0);
    },
  );
});

describe('TemplateLibrary', () => {
  it('lets a viewer page, search and inspect without exposing writes and clears on access changes', async () => {
    const { element, button, click, change, list, accessKey, close, closed, settle } = await setup(false);
    expect(list).toHaveBeenCalledWith(false, '', 0, 10);
    expect(button('new')).toBeNull();
    expect(button('retire')).toBeNull();
    await click('next');
    expect(list).toHaveBeenLastCalledWith(false, '', 10, 10);
    await click('previous');
    change('#template-search', ' Spring ');
    await click('search');
    expect(list).toHaveBeenLastCalledWith(false, 'Spring', 0, 10);
    await click('preview');
    expect(button('update')).toBeNull();
    expect(element.textContent).toContain('Spring');
    accessKey.set('another-user');
    await settle();
    expect(close).toHaveBeenCalled();
    expect(closed).toHaveBeenCalledOnce();
    expect(element.textContent).not.toContain('Spring');
  });

  it('does not show invalid settings during defaults loading and still permits browsing', async () => {
    const { element, button, click, fixture, settle } = await setup(true, '');
    expect(element.textContent).not.toContain('templates.invalid');
    expect(button('new')?.disabled).toBe(true);
    await click('preview');
    expect(button('update')?.disabled).toBe(true);
    fixture.componentRef.setInput('marker', 'ready');
    await settle();
    expect(element.textContent).toContain('templates.invalid');
  });

  it('keeps a duplicate name editable and creates only after a deliberate confirmation', async () => {
    const { click, button, change, create, element } = await setup();
    await click('new');
    expect(button('confirm-save')?.disabled).toBe(true);
    change('#template-name', 'Spring');
    create.mockRejectedValueOnce(new TemplateError('TEMPLATE_NAME_TAKEN'));
    await click('confirm-save');
    expect(element.textContent).toContain('templates.duplicate');
    expect(element.querySelector<HTMLInputElement>('#template-name')?.value).toBe('Spring');
    change('#template-name', ' Autumn ');
    await click('confirm-save');
    expect(create).toHaveBeenLastCalledWith({
      name: 'Autumn', inSession: false, configuration, expectedCreationMarker: 'creation-marker',
    });
    expect(element.textContent).toContain('templates.saved');
  });

  it('requires explicit consent to replace an incompatible release policy and discards consent on cancel', async () => {
    const { fixture, element, button, click, preview, update } = await setup();
    preview.mockResolvedValue({
      ...source, inheritPublication: false, publicationOverride: { score: 'SESSION_CLOSE', review: 'SESSION_CLOSE' },
      problems: [{ field: 'publication', code: 'REFTEST_PUBLICATION_INVALID', position: null }],
    });
    for (const cancel of [true, false]) {
      await click('preview');
      await click('update');
      const checkbox = element.querySelector<HTMLInputElement>('#template-policy-ack')!;
      expect(checkbox.checked).toBe(false);
      expect(button('confirm-save')?.disabled).toBe(true);
      await fixture.componentInstance['confirm']();
      expect(update).not.toHaveBeenCalled();
      checkbox.click();
      fixture.detectChanges();
      expect(button('confirm-save')?.disabled).toBe(false);
      if (cancel) await click('cancel');
    }
    await click('confirm-save');
    expect(update).toHaveBeenCalledOnce();
    expect(update).toHaveBeenCalledWith({
      id: item.id, expectedVersion: item.version, name: item.name, inSession: false,
      expectedCreationMarker: 'creation-marker', configuration,
    });
  });

  it('never replaces a hidden setting and only allows retirement by separate confirmation', async () => {
    const { click, button, preview, retire, update } = await setup();
    preview.mockResolvedValueOnce({
      ...source, inheritScoring: false, problems: [{ field: 'scoring', code: 'TEMPLATE_FORBIDDEN' }],
    });
    await click('preview');
    expect(button('update')).toBeNull();
    await click('cancel');
    await click('retire');
    await click('cancel');
    expect(retire).not.toHaveBeenCalled();
    await click('retire');
    await click('confirm-retire');
    expect(retire).toHaveBeenCalledWith({ id: item.id, expectedVersion: item.version, inSession: false });
    expect(preview).toHaveBeenCalledOnce();
    expect(update).not.toHaveBeenCalled();
  });

  it('refreshes stale defaults without replaying or losing the source and proposed name', async () => {
    const { fixture, button, click, change, update, settle } = await setup();
    const refresh = vi.fn();
    fixture.componentInstance.refreshDefaults.subscribe(refresh);
    await click('preview');
    await click('update');
    change('#template-name', 'Autumn');
    update.mockRejectedValueOnce(new TemplateError('CREATION_DEFAULTS_STALE'));
    await click('confirm-save');
    expect(refresh).toHaveBeenCalledOnce();
    fixture.componentRef.setInput('marker', 'refreshed');
    fixture.componentRef.setInput('configuration', { ...configuration });
    await settle();
    expect(button('confirm-save')).toBeNull();
    await fixture.componentInstance['confirm']();
    await click('review-defaults');
    expect(update).toHaveBeenCalledOnce();
    await click('confirm-save');
    expect(update).toHaveBeenLastCalledWith({
      id: item.id, expectedVersion: item.version, name: 'Autumn', inSession: false,
      expectedCreationMarker: 'refreshed', configuration,
    });
  });

  it('retains the proposed name on a conflict and requires a separate save-as-new confirmation', async () => {
    const { click, change, element, create, update, button } = await setup();
    await click('preview');
    await click('update');
    change('#template-name', 'Summer');
    update.mockRejectedValueOnce(new TemplateError('TEMPLATE_CONFLICT'));
    await click('confirm-save');
    expect(button('confirm-save')).toBeNull();
    await click('copy');
    expect(element.querySelector<HTMLInputElement>('#template-name')?.value).toBe('Summer');
    expect(create).not.toHaveBeenCalled();
    await click('confirm-save');
    expect(create).toHaveBeenCalledOnce();
    expect(update).toHaveBeenCalledOnce();
  });

  it('blocks dismissal and duplicate confirmation, then reads the list after an ambiguous write', async () => {
    const { click, button, escape, element, update, closed, list, settle } = await setup();
    await click('preview');
    await click('update');
    let reject!: (error: Error) => void;
    update.mockReturnValueOnce(new Promise((_, fail) => reject = fail));
    button('confirm-save')!.click();
    button('confirm-save')!.click();
    escape();
    expect(closed).not.toHaveBeenCalled();
    reject(new TemplateError('TEMPLATE_UNCONFIRMED'));
    await settle();
    expect(list).toHaveBeenCalledTimes(2);
    expect(update).toHaveBeenCalledOnce();
    expect(element.textContent).toContain('templates.unconfirmed');
    expect(button('confirm-save')).toBeNull();
    escape();
    expect(closed).toHaveBeenCalledOnce();
  });
});

import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { describe, expect, it, vi } from 'vitest';
import { GroupEdit, ParticipantGroupEditor, validGroupEdit } from './participant-group-editor';

const group = { id: 'group', name: 'Spring', count: 2, version: '2' };

function setup(edit: GroupEdit) {
  TestBed.configureTestingModule({ imports: [ParticipantGroupEditor], providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(ParticipantGroupEditor);
  const changed = vi.fn();
  fixture.componentInstance.changed.subscribe(changed);
  fixture.componentRef.setInput('edit', edit);
  fixture.detectChanges();
  return { changed, element: fixture.nativeElement as HTMLElement };
}

describe('ParticipantGroupEditor', () => {
  it('accepts a short organizational name and rejects empty, duplicate or identifying input', () => {
    const draft: GroupEdit = { kind: 'group', action: 'create', group: null, name: '' };
    for (const name of ['', '  ', 'a'.repeat(101), 'mail@example.invalid', 'one\ntwo'])
      expect(validGroupEdit({ ...draft, name })).toBe(false);
    expect(validGroupEdit({ ...draft, name: 'a'.repeat(100) })).toBe(true);
    expect(validGroupEdit({ ...draft, action: 'rename', group, name: '  Spring ' })).toBe(false);
    const { element, changed } = setup(draft);
    const input = element.querySelector<HTMLInputElement>('#group-name')!;
    expect(input.maxLength).toBe(100);
    expect(input.autocomplete).toBe('off');
    input.value = 'New';
    input.dispatchEvent(new Event('input'));
    expect(changed).toHaveBeenCalledWith({ ...draft, name: 'New' });
  });

  it('presents the affected group and scope without editable fields or automatic retirement', () => {
    const { element, changed } = setup({ kind: 'group', action: 'retire', group, name: group.name });
    expect(element.textContent).toContain(group.name);
    expect(element.textContent).toContain('participantGroups.retireHelp');
    expect(element.querySelector('input')).toBeNull();
    expect(changed).not.toHaveBeenCalled();
  });
});

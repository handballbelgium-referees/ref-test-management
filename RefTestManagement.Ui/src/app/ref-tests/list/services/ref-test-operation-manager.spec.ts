import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { TranslateService } from '@ngx-translate/core';
import { Banner } from '../../../services/banner';
import { RetiredRecords } from '../../services/ref-test-cache-updater';
import { RefTestData } from '../../services/ref-test-data';
import { RefTestLocalStateManager } from './ref-test-local-state-manager';
import { RefTestSelectionManager } from './ref-test-selection-manager';
import { describe, expect, it, vi } from 'vitest';
import { RefTestOperationManager, remainingSelection } from './ref-test-operation-manager';

describe('mail selection after queue acknowledgment', () => {
  it('retains rejected targets for a targeted retry', () => {
    const original = new Set(['a', 'b', 'c']);
    expect([...remainingSelection(original, new Set(['a', 'b']))]).toEqual(['c']);
    expect(remainingSelection(original, new Set())).toEqual(original);
    expect(remainingSelection(original, original).size).toBe(0);
  });
});

it('T89-04 blocks an already open bulk action immediately when a target is concealed', () => {
  const concealed = signal<string | undefined>(undefined);
  const selectedIds = signal(new Set(['affected', 'other']));
  const deleteRefTests = vi.fn();
  TestBed.configureTestingModule({ providers: [
    RefTestOperationManager,
    Banner,
    { provide: TranslateService, useValue: {} },
    { provide: RetiredRecords, useValue: { isConcealed: (id: string) => concealed() === id } },
    { provide: RefTestData, useValue: { deleteRefTests } },
    { provide: RefTestSelectionManager, useValue: { selectedIds } },
    { provide: RefTestLocalStateManager, useValue: {} },
  ] });
  const manager = TestBed.inject(RefTestOperationManager);
  manager.deleteDialog.initiate();
  TestBed.tick();
  expect(manager.deleteDialog.show()).toBe(true);
  concealed.set('affected');
  manager.deleteDialog.confirm();
  expect(deleteRefTests).not.toHaveBeenCalled();
  TestBed.tick();
  expect(manager.deleteDialog.show()).toBe(false);
  expect([...selectedIds()]).toEqual(['other']);
});

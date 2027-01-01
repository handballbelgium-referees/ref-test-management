import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { AuditLogEntryData } from './audit-log-entry-data';

describe('AuditLogEntryData', () => {
  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });

    const translate = TestBed.inject(TranslateService);
    translate.setTranslation(
      'en',
      {
        'audit-logs': {
          failureCode: {
            SizeLimitExceeded: 'Export too large for email',
          },
          field: {
            failureCode: 'Failure reason',
            templateFields: 'Changed fields',
            groupMembersAffected: 'Members affected',
          },
          templateField: {
            Name: 'Template name', Questions: 'Question selection', Duration: 'Time limit',
            Invitations: 'Invitation timing', Results: 'Result emails', Scoring: 'Scoring rules',
            Publication: 'Result publication', Retirement: 'Retirement',
          },
        },
      },
      true,
    );
    await new Promise<void>((resolve) => {
      translate.use('en').subscribe(() => resolve());
    });
  });

  afterEach(() => TestBed.resetTestingModule());

  it('shows only the affected member count for each recognized group event', async () => {
    const fixture = TestBed.createComponent(AuditLogEntryData);
    const root: HTMLElement = fixture.nativeElement;
    const actions = {
      Created: 0, Renamed: 0, Added: 1, Corrected: 1, Renewed: 1,
      Removed: 1, Withdrawn: 2, Expired: 1, Retired: 3,
    };
    for (const [reason, count] of Object.entries(actions)) {
      fixture.componentRef.setInput('data', JSON.stringify({
        groupId: 'already-in-stream', revision: 17, reason, count,
        groupName: 'Hidden', memberId: 'Hidden', contact: { old: 'Hidden', new: 'Hidden' },
      }));
      await fixture.whenStable();
      expect(Array.from(root.children, child => child.textContent?.trim()))
        .toEqual(['Members affected', String(count)]);
    }
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('nl', { 'audit-logs': { field: { groupMembersAffected: 'Betrokken leden' } } });
    await new Promise<void>(resolve => translate.use('nl').subscribe(() => resolve()));
    await fixture.whenStable();
    expect(root.children[0].textContent?.trim()).toBe('Betrokken leden');
  });

  it('never sends malformed group changes through the generic field renderer', async () => {
    const fixture = TestBed.createComponent(AuditLogEntryData);
    const change = { groupId: 'group-stream', revision: 1, reason: 'Added', count: 1, email: 'Hidden' };
    for (const data of [
      '{', 'null', '"Hidden"', JSON.stringify([change]),
      JSON.stringify({ GroupId: 'Hidden', Reason: 'Added', Count: 1, Revision: 1 }),
      ...[
        { groupId: null }, { groupId: undefined }, { revision: '1' }, { revision: -1 },
        { reason: 'Hidden' }, { reason: ['Added'] }, { reason: 'Created' }, { reason: 'Renamed' },
        { count: null }, { count: -1 }, { count: 0.1 }, { count: 2 }, { count: '1' },
        { count: { old: 'Hidden', new: 'Hidden' } }, { reason: 'Withdrawn', count: 0 },
      ].map(invalid => JSON.stringify({ ...change, ...invalid })),
    ]) {
      fixture.componentRef.setInput('data', data);
      await fixture.whenStable();
      expect(fixture.nativeElement.textContent.trim()).toBe('');
    }
  });

  it('shows only recognized template categories and translates them again on a language change', async () => {
    const fixture = TestBed.createComponent(AuditLogEntryData);
    fixture.componentRef.setInput('data', JSON.stringify({
      templateId: 'already-in-stream', revision: 17, name: 'Unexpected name',
      fields: ['Name', 'Questions', 'Duration', 'Invitations', 'Results', 'Scoring', 'Publication', 'Retirement',
        'Unknown category', 'Duration', { old: 'Unexpected value' }],
    }));
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const text = () => Array.from(root.children, child => child.textContent?.trim());
    expect(text()).toEqual(['Changed fields', 'Template name, Question selection, Time limit, Invitation timing, ' +
      'Result emails, Scoring rules, Result publication, Retirement']);

    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('nl', {
      'audit-logs': { field: { templateFields: 'Gewijzigde velden' }, templateField: { Name: 'Sjabloonnaam' } },
    });
    await new Promise<void>(resolve => translate.use('nl').subscribe(() => resolve()));
    await fixture.whenStable();
    expect(text()[0]).toBe('Gewijzigde velden');
    expect(text()[1]).toContain('Sjabloonnaam');
  });

  it('never falls back to generic field rendering for malformed template events', async () => {
    const fixture = TestBed.createComponent(AuditLogEntryData);
    for (const fields of [null, 'Name', ['Unsupported'], { old: 'Hidden', new: 'Hidden' }]) {
      fixture.componentRef.setInput('data', JSON.stringify({ templateId: 'id', revision: 2, fields, name: 'Hidden' }));
      await fixture.whenStable();
      expect(fixture.nativeElement.textContent.trim()).toBe('');
    }
  });

  it('renders the old and new audit timestamps in Brussels with seconds', async () => {
    const fixture = TestBed.createComponent(AuditLogEntryData);
    fixture.componentRef.setInput('data', JSON.stringify({
      scheduledAt: { old: '2027-03-28T00:59:59', new: '2027-03-28T03:00:00+02:00' },
    }));
    fixture.detectChanges();
    await fixture.whenStable();
    const text = fixture.nativeElement.textContent;
    expect(text).toContain('28/03/2027 01:59:59');
    expect(text).toContain('28/03/2027 03:00:00');
  });

  it('translates personal data export failure codes in audit details', async () => {
    const fixture: ComponentFixture<AuditLogEntryData> = TestBed.createComponent(AuditLogEntryData);
    fixture.componentRef.setInput('data', JSON.stringify({ failureCode: 'SizeLimitExceeded' }));
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('Failure reason');
    expect(fixture.nativeElement.textContent).toContain(
      'Export too large for email',
    );
  });
});

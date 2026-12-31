import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { describe, expect, it } from 'vitest';
import { IsolatedBannerManager } from '../../../../../services/banner';
import { ApproveRefTestsDialog } from './approve-ref-tests-dialog';

describe('ApproveRefTestsDialog', () => {
  it('associates the warning with its deadline and allows a mixed selection', () => {
    TestBed.configureTestingModule({ providers: [provideTranslateService({ lang: 'en' })] });
    TestBed.inject(TranslateService).setTranslation('en', { scheduleApproval: { deadline: 'Deadline {{ time }}' } });
    const fixture = TestBed.createComponent(ApproveRefTestsDialog);
    const ref = fixture.componentRef;
    const root: HTMLElement = fixture.nativeElement;
    const closed = {
      id: 'closed', name: 'Closed', email: '', scheduledAt: '2021-07-01T10:00:00Z',
      schedule: { timeZoneId: 'UTC', startBeforeUtc: '2021-07-02T10:00:00Z' },
    };
    const legacy = { id: 'open', name: 'Open', email: '', scheduledAt: null, schedule: null };
    ref.setInput('bannerManager', new IsolatedBannerManager());
    ref.setInput('show', true);
    ref.setInput('loading', false);
    ref.setInput('refTests', [closed, legacy]);
    fixture.detectChanges();

    const rows = root.querySelectorAll('li');
    expect(rows[0].textContent).toContain('12:00:00');
    expect(rows[0].textContent).toContain('Europe/Brussels (UTC+02:00)');
    expect(rows[0].querySelector('[role=alert]')?.textContent).toContain('scheduleApproval.closed');
    expect(rows[1].querySelector('[role=alert]')).toBeNull();
    const confirm = root.querySelectorAll('button')[1];
    expect(confirm.disabled).toBe(false);
    ref.setInput('refTests', [closed]);
    fixture.detectChanges();
    expect(confirm.disabled).toBe(true);
  });
});

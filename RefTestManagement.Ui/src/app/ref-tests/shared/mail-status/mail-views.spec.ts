import { outputBinding } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import en from '../../../../../public/i18n/en.json';
import { RefTestTableRow } from '../../list/components/ref-test-display/ref-test-table-row/ref-test-table-row';
import { RefTestMobileCard } from '../../list/components/ref-test-display/ref-test-mobile-card/ref-test-mobile-card';
import { StatusInfoCard } from '../../detail/components/ref-test-detail-tab/components/status-info-card/status-info-card';

describe('Organizer mail indicators', () => {
  const delivery = { invitation: 'accepted', result: 'queued' };
  const test = {
    id: 'one', status: 'COMPLETED', delivery, invitationSent: true, resultsSent: true,
    sendInvitationsAutomatically: true, sendResultsAutomatically: false,
  };

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideTranslateService({ fallbackLang: 'en' })],
    });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation('en', en);
    translate.use('en');
  });

  function expectIcons(host: HTMLElement) {
    expect(host.textContent).not.toContain('Accepted by provider');
    const icons = host.querySelectorAll<HTMLButtonElement>('app-mail-status button');
    expect(icons).toHaveLength(2);
    expect(icons[0].getAttribute('aria-label')).toBe('Invitation sent');
    expect(icons[1].getAttribute('aria-label')).toBe('Results resend pending');
    expect(icons[0].querySelector('svg')).toBeTruthy();
    expect(icons[1].querySelector('circle')).toBeTruthy();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate');
    icons[1].click();
    expect(navigate).not.toHaveBeenCalled();
  }

  it('uses neutral detail headings and icon-only states', () => {
    const fixture = TestBed.createComponent(StatusInfoCard);
    for (const [name, value] of Object.entries(test)) {
      if (name !== 'id') fixture.componentRef.setInput(name, value);
    }
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    expectIcons(host);
    expect(Array.from(host.querySelectorAll('dt'), el => el.textContent.trim())).toEqual([
      'Invitation', 'Results',
    ]);
  });

  for (const view of [RefTestTableRow, RefTestMobileCard]) {
    it(view.name + ' preserves retry eligibility without navigating or sending on icon tap', () => {
      const selection = vi.fn();
      const fixture = TestBed.createComponent<RefTestMobileCard | RefTestTableRow>(view, {
        bindings: [outputBinding('toggleSelection', selection)],
      });
      const host: HTMLElement = fixture.nativeElement;
      fixture.componentRef.setInput('refTest', test);
      fixture.componentRef.setInput('selected', false);
      fixture.componentRef.setInput('showCheckboxes', true);
      fixture.componentRef.setInput('passingPercentage', 70);
      fixture.componentRef.setInput('visibleColumns', new Set(['invitation', 'results']));
      fixture.detectChanges();
      expectIcons(host);
      expect(selection).not.toHaveBeenCalled();
      expect(host.textContent).not.toContain(en.retry_select);
      const failed = { ...test, delivery: { invitation: 'unknown', result: 'failed' } };
      fixture.componentRef.setInput('refTest', failed);
      fixture.detectChanges();
      const retry = Array.from(host.querySelectorAll('button')).filter(
        button => button.textContent.trim() === en.retry_select,
      );
      expect(retry).toHaveLength(1);
      retry[0].click();
      expect(selection).toHaveBeenCalledExactlyOnceWith('one');
      fixture.componentRef.setInput('refTest', { ...failed, isAnonymized: true });
      fixture.detectChanges();
      expect(host.textContent).not.toContain(en.retry_select);
    });
  }
});

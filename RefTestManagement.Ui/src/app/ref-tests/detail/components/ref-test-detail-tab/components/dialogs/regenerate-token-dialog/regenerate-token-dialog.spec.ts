import { TestBed } from '@angular/core/testing';
import { provideTranslateService } from '@ngx-translate/core';
import { afterEach, expect, it } from 'vitest';
import { IsolatedBannerManager } from '../../../../../../../services/banner';
import { RegenerateTokenDialog } from './regenerate-token-dialog';

afterEach(() => {
  TestBed.resetTestingModule();
  document.body.style.overflow = '';
});

it('explains why a legacy invitation may need review', () => {
  TestBed.configureTestingModule({ providers: [provideTranslateService()] });
  const fixture = TestBed.createComponent(RegenerateTokenDialog);
  fixture.componentRef.setInput('bannerManager', new IsolatedBannerManager());
  fixture.componentRef.setInput('show', true);
  fixture.componentRef.setInput('loading', false);
  fixture.detectChanges();
  expect(fixture.nativeElement.textContent).toContain('edit_participant.legacy_review');
});

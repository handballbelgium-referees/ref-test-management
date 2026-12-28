import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PermissionsService } from '../../../../auth/services/permissions';
import { Permissions } from '../../../../auth/models/permissions';
import { safeBands, StaffAssistant } from './staff-assistant';

describe('StaffAssistant', () => {
  const url = '/Account/AssistantSummary';
  const claims = signal<string[]>([]);
  let http: HttpTestingController;
  beforeEach(() => {
    claims.set([Permissions.Assistant.Use, Permissions.RefTests.ViewList]);
    TestBed.configureTestingModule({
      imports: [StaffAssistant],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideTranslateService({ fallbackLang: 'en' }),
        {
          provide: PermissionsService,
          useValue: { hasPermission: (id: string) => claims().includes(id) },
        },
      ],
    });
    TestBed.inject(TranslateService).setTranslation('en', {
      assistant: {
        prompts: { overview: 'Overview', training: 'Training' },
        guard: 'Guard',
        context: 'Bands',
        pending: 'Pending',
        copied: 'Copied',
        manual: 'Copy manually',
      },
    });
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => {
    http.verify();
    vi.unstubAllGlobals();
  });
  function setup() {
    const fixture = TestBed.createComponent(StaffAssistant);
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    return { root, fixture };
  }
  it.each([Permissions.RefTests.ViewList, Permissions.Assistant.Use])(
    'requires more than %s',
    (only) => {
      claims.set([only]);
      const { root } = setup();
      http.expectNone(url);
      expect(root.querySelector('details')).toBeNull();
    },
  );
  it.each([204, 403, 503])('stays hidden on disabled or denied response %i', (status) => {
    const { root, fixture } = setup();
    http.expectOne(url).flush(null, { status, statusText: 'Unavailable' });
    fixture.detectChanges();
    expect(root.querySelector('details')).toBeNull();
  });
  it('only accepts allowlisted fields and bands', () => {
    expect(
      safeBands({
        pending: '5–9',
        email: '10–24',
        completed: 4,
        expired: '5–9 extra',
        inProgress: null,
      }),
    ).toEqual([{ key: 'pending', band: '5–9' }]);
    expect(safeBands(null)).toEqual([]);
  });
  it('copies only the reviewed text on request, and hides it on revocation', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal('navigator', { clipboard: { writeText } });
    const { root, fixture } = setup();
    http
      .expectOne({ method: 'GET', url })
      .flush({ pending: '5–9', completed: null, unknown: 'private' });
    fixture.detectChanges();
    const preview = root.querySelector('textarea')!;
    expect(preview.readOnly).toBe(true);
    expect(preview.value).toBe('Overview\nGuard\nBands\nPending 5–9');
    expect(writeText).not.toHaveBeenCalled();
    root.querySelector('button')!.click();
    await fixture.whenStable();
    expect(writeText).toHaveBeenCalledExactlyOnceWith(preview.value);
    const select = root.querySelector('select')!;
    expect(select.options.length).toBe(8);
    select.value = 'training';
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(preview.value).toBe('Training\nGuard');
    claims.set([]);
    fixture.detectChanges();
    expect(root.querySelector('textarea')).toBeNull();
  });
  it('leaves the preview available if clipboard access is refused', async () => {
    vi.stubGlobal('navigator', {
      clipboard: { writeText: vi.fn().mockRejectedValue(new Error('denied')) },
    });
    const { root, fixture } = setup();
    http.expectOne(url).flush({});
    fixture.detectChanges();
    root.querySelector('button')!.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(root.querySelector('[role=status]')?.textContent).toContain('Copy manually');
    expect(root.querySelector('textarea')?.value).toBe('Overview\nGuard');
  });
});

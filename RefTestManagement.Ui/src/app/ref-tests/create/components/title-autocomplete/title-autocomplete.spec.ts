import { registerLocaleData } from '@angular/common';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { Subject } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { GetRefTestTitlesGQL, ResolveTitleMatchGQL } from '../../../../../../graphql/generated';
import { OrganizerSession } from '../../../../auth/services/organizer-session';
import { TitleAutocomplete } from './title-autocomplete';

interface ITitleSearchResult {
  data?: {
    refTestTitles?: {
      totalCount?: number;
      edges?: Array<{ node?: { id?: string | null; value?: string | null } | null } | null> | null;
      pageInfo?: { hasNextPage?: boolean; endCursor?: string | null } | null;
    } | null;
  };
  loading: boolean;
  error?: unknown;
}

interface ITitleAutocompleteHarness {
  onFocus(): void;
  onSearchInput(event: Event): void;
  onManualEntry(): void;
  onBlur(): void;
  searchError(): boolean;
  suggestions(): Array<{ id?: string; value: string }>;
}

describe('TitleAutocomplete', () => {
  const suspension = new Subject<boolean>();
  const results: Subject<ITitleSearchResult>[] = [];
  const exactResults: Subject<ITitleSearchResult>[] = [];
  const fetchMore = vi.fn(() => Promise.resolve());
  const watch = vi.fn(() => {
    const result = new Subject<ITitleSearchResult>();
    results.push(result);
    return { valueChanges: result.asObservable(), fetchMore };
  });
  const fetch = vi.fn(() => {
    const result = new Subject<ITitleSearchResult>();
    exactResults.push(result);
    return result.asObservable();
  });

  beforeEach(async () => {
    results.length = 0;
    exactResults.length = 0;
    watch.mockClear();
    fetchMore.mockClear();
    fetch.mockClear();
    const englishLocale = await import('@angular/common/locales/en');
    registerLocaleData(englishLocale.default, 'en-BE');
    TestBed.configureTestingModule({
      imports: [TitleAutocomplete],
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: OrganizerSession, useValue: { suspensionChanges: suspension } },
        { provide: ResolveTitleMatchGQL, useValue: { fetch } },
        { provide: GetRefTestTitlesGQL, useValue: { watch, fetch } },
      ],
    });
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation(
      'en',
      {
        common: { retry: 'Retry' },
        ref_tests: {
          create: {
            form: {
              title: {
                label: 'RefTest Title',
                placeholder: 'Search for a title',
                tooltip: 'Example: Training {{date}}',
                search_error: 'Could not search titles.',
                no_results: 'No existing titles found',
                create_new: 'Press Enter to create a new title',
              },
            },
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

  it.each(['current', 'retyped', 'copied'])('confirms only the original verified proposal (%s)', async mode => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(TitleAutocomplete);
      const component = fixture.componentInstance;
      fixture.detectChanges();
      const type = (value: string) => component['onSearchInput']({ target: { value } } as unknown as Event);
      type('Training');
      await vi.advanceTimersByTimeAsync(300);
      const empty = { loading: false, data: { refTestTitles: {
        edges: [], totalCount: 0, pageInfo: { hasNextPage: false },
      } } };
      results[0].next(empty);
      fixture.detectChanges();
      component['onManualEntry']();
      exactResults[0].next(empty);
      const choice = component['selectedTitle']()!;
      expect(fetch).toHaveBeenLastCalledWith(expect.objectContaining({ variables: { value: 'Training' } }));
      if (mode === 'retyped') {
        type('Different');
        type('Training');
      }
      expect(component.isVerifiedProposal(mode === 'copied' ? { ...choice } : choice)).toBe(mode === 'current');
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(['change', 'clear', 'select', 'destroy', 'complete', 'retry', 'page', 'exact', 'blur'])(
    'handles suspended title work on %s', async mode => {
      vi.useFakeTimers();
      try {
        const fixture = TestBed.createComponent(TitleAutocomplete);
        fixture.detectChanges();
        const component = fixture.componentInstance;
        const enter = (value: string) => component['onSearchInput']({ target: { value } } as unknown as Event);
        const row = { id: 'one', value: 'Training 1' };
        const response = { loading: false, data: { refTestTitles: {
          edges: [{ node: row }], pageInfo: { hasNextPage: true, endCursor: 'one' },
        } } };
        let rejectPage!: (error: Error) => void;
        const page = new Promise<void>((_, reject) => { rejectPage = reject; });
        enter('Training');
        await vi.advanceTimersByTimeAsync(300);
        if (['complete', 'page', 'exact', 'blur'].includes(mode)) {
          results[0].next(response);
          fixture.detectChanges();
        }
        if (mode === 'page') {
          fetchMore.mockReturnValueOnce(page);
          component['onRetryLoadMore']();
          expect(fetchMore).toHaveBeenCalledOnce();
        }
        if (mode === 'exact') component['onManualEntry']();
        if (mode === 'blur') {
          component['onBlur']();
          await vi.advanceTimersByTimeAsync(450);
        }
        suspension.next(true);
        if (mode === 'change') enter('New');
        if (mode === 'clear') component['onClear']();
        if (mode === 'select') component['onSelectTitle'](row);
        if (mode === 'destroy') fixture.destroy();
        await vi.advanceTimersByTimeAsync(500);
        expect(watch).toHaveBeenCalledOnce();
        suspension.next(false);
        suspension.next(false);
        await vi.advanceTimersByTimeAsync(500);
        if (mode === 'exact' || mode === 'blur') {
          expect(fetch).toHaveBeenCalledTimes(2);
          exactResults[0].next(response);
          expect(component['selectedTitle']()).toBeNull();
          exactResults[1].next({ loading: false, data: { refTestTitles: { edges: [], totalCount: 0, pageInfo: { hasNextPage: false } } } });
          expect(component['selectedTitle']()?.name).toBe(mode === 'blur' ? undefined : 'Training');
        }
        if (['change', 'page', 'retry'].includes(mode)) {
          expect(watch).toHaveBeenCalledTimes(2);
          expect(watch).toHaveBeenLastCalledWith(expect.objectContaining({
            fetchPolicy: 'network-only', variables: expect.objectContaining({
              where: { value: { contains: mode === 'change' ? 'New' : 'Training' } },
            }),
          }));
          results[0].next({ loading: false, error: new Error() });
          if (mode === 'retry') {
            results[1].error(new Error());
            fixture.detectChanges();
            expect(component['searchError']()).toBe(true);
            suspension.next(true);
            suspension.next(false);
            await vi.advanceTimersByTimeAsync(11000);
            expect(watch).toHaveBeenCalledTimes(2);
            component['onRetrySearch']();
            await vi.advanceTimersByTimeAsync(300);
            expect(watch).toHaveBeenCalledTimes(3);
          }
          results.at(-1)!.next(response);
          if (mode === 'page') rejectPage(new Error());
          await vi.advanceTimersByTimeAsync(0);
          fixture.detectChanges();
          expect(component['suggestions']()).toEqual([row]);
          expect(component['loadingMoreError']()).toBe(false);
          expect(component['searchError']()).toBe(false);
        } else expect(watch).toHaveBeenCalledOnce();
      } finally {
        vi.useRealTimers();
      }
    },
  );

  it.each(['', 'Other', 'training'])('invalidates synchronously on replacement %j', value => {
    const fixture = TestBed.createComponent(TitleAutocomplete);
    const component = fixture.componentInstance;
    const original = { id: 'one', name: 'Training' };
    fixture.componentRef.setInput('initialTitle', original);
    fixture.detectChanges();
    const emit = vi.fn();
    component.selectTitle.subscribe(emit);
    expect(component.matches(original)).toBe(true);
    component['onSearchInput']({ target: { value } } as unknown as Event);
    expect(emit).toHaveBeenCalledWith({ name: '' });
    expect(component.matches(original)).toBe(false);
    fixture.componentRef.setInput('initialTitle', null);
    fixture.detectChanges();
    expect(component['searchTerm']()).toBe(value);
    component['onSearchInput']({ target: { value: 'Training' } } as unknown as Event);
    expect(component.matches(original)).toBe(false);
    component['onClear']();
    expect(component['searchTerm']()).toBe('');
    expect(component.matches(original)).toBe(false);
  });

  it.each([{}, { edges: [] }, { edges: [], totalCount: 1, pageInfo: { hasNextPage: false } }])(
    'ignores obsolete exact results and refuses an incomplete no-match response %j', async connection => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(TitleAutocomplete);
      const component = fixture.componentInstance;
      fixture.detectChanges();
      const emit = vi.fn();
      component.selectTitle.subscribe(emit);
      for (const term of ['A', 'B']) {
        component['onSearchInput']({ target: { value: term } } as unknown as Event);
        await vi.advanceTimersByTimeAsync(300);
        results.at(-1)!.next({ loading: false, data: { refTestTitles: { edges: [] } } });
        fixture.detectChanges();
        component['onManualEntry']();
      }
      exactResults[0].next({ loading: false, data: { refTestTitles: { edges: [] } } });
      exactResults[1].next({ loading: false, data: { refTestTitles: connection } });
      expect(emit).not.toHaveBeenCalled();
      expect(component['searchError']()).toBe(true);
    } finally {
      vi.useRealTimers();
    }
  });

  it('does not turn a malformed suggestion into a proposed name', async () => {
    const fixture = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance;
    component['onSearchInput']({ target: { value: 'Missing' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({ loading: false, data: { refTestTitles: { edges: [{ node: { value: 'Missing' } }] } } });
    fixture.detectChanges();
    expect(component['searchError']()).toBe(true);
    expect(component['suggestions']()).toEqual([]);
    component['onManualEntry']();
    expect(fetch).not.toHaveBeenCalled();
  });

  it.each([0, 299, 'before timer', 300, 301].flatMap(timing => [false, true].map(edit => ({ timing, edit }))))(
    'keeps one fresh first page on focus at $timing with equivalent edit $edit', async ({ timing, edit }) => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(TitleAutocomplete);
      const component = fixture.componentInstance;
      fixture.detectChanges();
      component['onSearchInput']({ target: { value: 'Training' } } as unknown as Event);
      await vi.advanceTimersByTimeAsync(300);
      const page = (key: string) => ({ loading: false, data: { refTestTitles: {
        edges: [{ node: { id: key, value: 'Training ' + key } }],
        pageInfo: { hasNextPage: true, endCursor: key },
      } } });
      results[0].next(page('old'));
      fixture.detectChanges();
      component['onRetryLoadMore']();
      expect(fetchMore).toHaveBeenCalledOnce();
      suspension.next(true);
      const elapsed = typeof timing === 'number' ? timing : 300;
      const refocus = () => {
        component['onFocus']();
        if (edit) component['onSearchInput']({ target: { value: ' Training ' } } as unknown as Event);
      };
      if (timing === 'before timer') setTimeout(refocus, 300);
      suspension.next(false);
      await vi.advanceTimersByTimeAsync(elapsed);
      if (timing !== 'before timer') refocus();
      await vi.advanceTimersByTimeAsync(Math.max(0, 300 - elapsed));
      expect(watch).toHaveBeenCalledTimes(2);
      expect(watch).toHaveBeenLastCalledWith(expect.objectContaining({ fetchPolicy: 'network-only' }));
      results[1].next({ ...page('cached'), loading: true });
      fixture.detectChanges();
      expect(component['suggestions']()).toEqual([]);
      expect(component['hasNextPage']()).toBe(false);
      component['onBlur']();
      component['onFocus']();
      await vi.advanceTimersByTimeAsync(450);
      expect(watch).toHaveBeenCalledTimes(2);
      results[1].next(page('fresh'));
      fixture.detectChanges();
      results[0].next(page('late'));
      fixture.detectChanges();
      expect(component['suggestions']().map(item => item.id)).toEqual(['fresh']);
      component['onRetryLoadMore']();
      expect(fetchMore).toHaveBeenLastCalledWith(expect.objectContaining({ variables: { after: 'fresh' } }));
      expect(fetch).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(['absent', 'unique', 'ambiguous', 'incomplete', 'failure', 'escape', 'edit', 'clear', 'select', 'destroy', 'passive'])(
    'T88 retries the failed proof only for a current explicit choice (%s)', async mode => {
      vi.useFakeTimers();
      try {
        const fixture = TestBed.createComponent(TitleAutocomplete);
        const component = fixture.componentInstance;
        const select = vi.fn();
        component.selectTitle.subscribe(select);
        fixture.detectChanges();
        const type = (value: string) => component['onSearchInput']({ target: { value } } as unknown as Event);
        const proof = (...ids: string[]) => ({ loading: false, data: { refTestTitles: {
          edges: ids.map(id => ({ node: { id, value: 'New' } })),
          totalCount: ids.length, pageInfo: { hasNextPage: false },
        } } });
        type('New');
        await vi.advanceTimersByTimeAsync(300);
        results[0].next(proof());
        fixture.detectChanges();
        if (mode === 'passive') {
          component['onBlur']();
          await vi.advanceTimersByTimeAsync(400);
        } else component['onManualEntry']();
        suspension.next(true);
        suspension.next(false);
        exactResults[1].error(new Error('offline'));
        fixture.detectChanges();
        expect(component['searchError']()).toBe(true);
        expect(select).not.toHaveBeenCalled();
        if (mode === 'escape' || mode === 'passive') {
          if (mode === 'escape') component['onKeyDown'](new KeyboardEvent('keydown', { key: 'Escape' }));
          component['onRetrySearch']();
          await vi.advanceTimersByTimeAsync(300);
          results.at(-1)!.next(proof());
          fixture.detectChanges();
          exactResults.at(-1)!.next(proof());
          expect(select).not.toHaveBeenCalled();
          return;
        }
        type(' New ');
        component['onRetrySearch']();
        for (const delay of [0, 299, 1, 1]) {
          await vi.advanceTimersByTimeAsync(delay);
          component['onRetrySearch']();
          component['onManualEntry']();
          type('New ');
        }
        expect(fetch).toHaveBeenCalledTimes(3);
        expect(watch).toHaveBeenCalledOnce();
        if (mode === 'edit') {
          type('Other');
          type('New');
        }
        if (mode === 'clear') component['onClear']();
        if (mode === 'select') component['onSelectTitle']({ id: 'two', value: 'New' });
        if (mode === 'destroy') fixture.destroy();
        exactResults[0].next(proof('obsolete'));
        if (mode === 'incomplete' || mode === 'failure') {
          if (mode === 'failure') exactResults[2].error(new Error('offline'));
          else exactResults[2].next({ loading: false, data: {} });
          expect(component['searchError']()).toBe(true);
          expect(select).not.toHaveBeenCalled();
          component['onRetrySearch']();
          expect(fetch).toHaveBeenCalledTimes(4);
        }
        exactResults.at(-1)!.next(mode === 'unique' ? proof('one') :
          mode === 'ambiguous' ? proof('one', 'two') : proof());
        if (mode === 'unique' || mode === 'select') {
          expect(select).toHaveBeenCalledExactlyOnceWith({ id: mode === 'unique' ? 'one' : 'two', name: 'New' });
        } else if (mode === 'clear') {
          expect(select).toHaveBeenCalledExactlyOnceWith({ name: '' });
        } else if (['edit', 'destroy', 'ambiguous'].includes(mode)) {
          expect(select).not.toHaveBeenCalled();
        } else expect(select).toHaveBeenCalledExactlyOnceWith({ name: 'New' });
        expect(component['ambiguous']()).toBe(mode === 'ambiguous');
      } finally {
        vi.useRealTimers();
      }
    },
  );

  it.each(['enter', 'blur', 'changed', 'clear', 'failed', 'ambiguous', 'escape', 'destroy'])(
    'separates interrupted explicit entry from passive lookup on %s', async mode => {
      vi.useFakeTimers();
      try {
        const fixture = TestBed.createComponent(TitleAutocomplete);
        const component = fixture.componentInstance;
        const select = vi.fn();
        component.selectTitle.subscribe(select);
        fixture.detectChanges();
        const type = (value: string) => component['onSearchInput']({ target: { value } } as unknown as Event);
        const page = (key: string) => ({ loading: false, data: { refTestTitles: {
          edges: [{ node: { id: key, value: 'Training ' + key } }],
          pageInfo: { hasNextPage: true, endCursor: key },
        } } });
        const absent = { loading: false, data: { refTestTitles: {
          edges: [], totalCount: 0, pageInfo: { hasNextPage: false },
        } } };
        type('Training');
        await vi.advanceTimersByTimeAsync(300);
        results[0].next(page('old'));
        fixture.detectChanges();
        component['onRetryLoadMore']();
        if (mode === 'blur') {
          component['onBlur']();
          await vi.advanceTimersByTimeAsync(400);
        } else {
          component['onManualEntry']();
          component['onManualEntry']();
        }
        expect(fetch).toHaveBeenCalledOnce();
        suspension.next(true);
        if (mode === 'changed') {
          type('Different');
          type('Training');
        }
        if (mode === 'clear') type('');
        if (mode === 'destroy') fixture.destroy();
        suspension.next(false);
        exactResults[0].next(absent);
        expect(select).not.toHaveBeenCalled();
        if (mode === 'clear' || mode === 'destroy') return;
        await vi.advanceTimersByTimeAsync(299);
        if (mode === 'enter') {
          type(' Training ');
          component['onFocus']();
        }
        if (mode === 'escape') component['onKeyDown'](new KeyboardEvent('keydown', { key: 'Escape' }));
        expect(watch).toHaveBeenCalledOnce();
        await vi.advanceTimersByTimeAsync(1);
        expect(watch).toHaveBeenCalledTimes(2);
        if (mode === 'failed') {
          results[1].next({ loading: false, error: new Error('offline') });
          fixture.detectChanges();
          expect(component['searchError']()).toBe(true);
          expect(fetch).toHaveBeenCalledOnce();
          component['onRetrySearch']();
          await vi.advanceTimersByTimeAsync(300);
        }
        results.at(-1)!.next(page('fresh'));
        fixture.detectChanges();
        if (mode === 'changed' || mode === 'escape') {
          expect(fetch).toHaveBeenCalledOnce();
          return;
        }
        expect(fetch).toHaveBeenCalledTimes(2);
        if (mode === 'enter') type('Training ');
        exactResults[1].next(mode === 'ambiguous' ? { loading: false, data: { refTestTitles: {
          edges: ['one', 'two'].map(id => ({ node: { id, value: 'Training' } })),
          totalCount: 2, pageInfo: { hasNextPage: false },
        } } } : absent);
        fixture.detectChanges();
        if (mode === 'enter' || mode === 'failed') {
          expect(select).toHaveBeenCalledExactlyOnceWith({ name: 'Training' });
        } else expect(select).not.toHaveBeenCalled();
        expect(component['ambiguous']()).toBe(mode === 'ambiguous');
      } finally {
        vi.useRealTimers();
      }
    },
  );

  it.each(['before', 'after', 'blurred'])('restarts paging with an unsettled blur check and focus %s resume', async mode => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(TitleAutocomplete);
      const component = fixture.componentInstance;
      fixture.detectChanges();
      component['onSearchInput']({ target: { value: 'Training' } } as unknown as Event);
      await vi.advanceTimersByTimeAsync(300);
      const page = (key: string) => ({ loading: false, data: { refTestTitles: {
        edges: [{ node: { id: key, value: 'Training ' + key } }],
        pageInfo: { hasNextPage: true, endCursor: key },
      } } });
      results[0].next(page('old'));
      fixture.detectChanges();
      component['onRetryLoadMore']();
      component['onBlur']();
      await vi.advanceTimersByTimeAsync(400);
      expect(fetch).toHaveBeenCalledOnce();
      suspension.next(true);
      if (mode === 'before') component['onFocus']();
      suspension.next(false);
      if (mode === 'after') component['onFocus']();
      await vi.advanceTimersByTimeAsync(300);
      expect(watch).toHaveBeenCalledTimes(2);
      expect(fetch).toHaveBeenCalledOnce();
      exactResults[0].next({ loading: false, data: { refTestTitles: {
        edges: [], totalCount: 0, pageInfo: { hasNextPage: false },
      } } });
      results[1].next(page('fresh'));
      fixture.detectChanges();
      expect(component['selectedTitle']()).toBeNull();
      expect(component['suggestions']().map(item => item.id)).toEqual(['fresh']);
      expect(fetch).toHaveBeenCalledTimes(mode === 'blurred' ? 2 : 1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps failed refreshes unavailable until an explicit fresh retry', async () => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(TitleAutocomplete);
      fixture.detectChanges();
      const component = fixture.componentInstance;
      component['onSearchInput']({ target: { value: 'Trial' } } as unknown as Event);
      await vi.advanceTimersByTimeAsync(300);
      suspension.next(true);
      suspension.next(false);
      await vi.advanceTimersByTimeAsync(300);
      results[1].error(new Error());
      fixture.detectChanges();
      component['onFocus']();
      await vi.advanceTimersByTimeAsync(500);
      expect(watch).toHaveBeenCalledTimes(2);
      expect(component['searchError']()).toBe(true);
      component['onRetrySearch']();
      component['onFocus']();
      await vi.advanceTimersByTimeAsync(300);
      expect(watch).toHaveBeenCalledTimes(3);
      expect(watch).toHaveBeenLastCalledWith(expect.objectContaining({ fetchPolicy: 'network-only' }));
      component['onClear']();
      results[2].next({ loading: false, data: { refTestTitles: { edges: [] } } });
      fixture.detectChanges();
      expect(component['searchSucceeded']()).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('ignores a delayed blur after refocus and input during recovery', async () => {
    vi.useFakeTimers();
    try {
      const fixture = TestBed.createComponent(TitleAutocomplete);
      const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
      fixture.detectChanges();
      component.onBlur();
      suspension.next(true);
      suspension.next(false);
      component.onFocus();
      component.onSearchInput({ target: { value: 'New' } } as unknown as Event);
      await vi.advanceTimersByTimeAsync(300);
      results[0].next({ loading: false, data: { refTestTitles: { edges: [] } } });
      fixture.detectChanges();
      await vi.advanceTimersByTimeAsync(500);
      expect(fetch).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('exposes the active listbox option and selects it with Enter', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();

    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    component.onFocus();
    component.onSearchInput({ target: { value: 'Training' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [
            { node: { id: 'title-1', value: 'Training A' } },
            { node: { id: 'title-2', value: 'Training B' } },
          ],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const input = fixture.nativeElement.querySelector('input') as HTMLInputElement;
    const listbox = fixture.nativeElement.querySelector('[role="listbox"]') as HTMLElement;
    expect(input.getAttribute('role')).toBe('combobox');
    expect(input.getAttribute('aria-expanded')).toBe('true');
    expect(input.getAttribute('aria-controls')).toBe(listbox.id);
    expect(listbox.querySelectorAll('[role="option"]')).toHaveLength(2);
    expect(input.hasAttribute('aria-activedescendant')).toBe(false);
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));

    input.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }),
    );
    fixture.detectChanges();
    expect(input.getAttribute('aria-activedescendant')).toBe('title-autocomplete-option-1');
    input.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }),
    );
    fixture.detectChanges();
    expect(selected).toEqual([{ id: 'title-2', name: 'Training B' }]);
    expect(input.getAttribute('aria-expanded')).toBe('false');
  });

  it.each([false, true])('Tab requires deliberate option navigation (%s)', async navigated => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    component.onFocus();
    component.onSearchInput({ target: { value: 'Training' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [{ node: { id: 'title-1', value: 'Training A' } }],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const input = fixture.nativeElement.querySelector('input') as HTMLInputElement;
    if (navigated) input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
    const tab = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    input.dispatchEvent(tab);
    fixture.detectChanges();

    expect(tab.defaultPrevented).toBe(false);
    expect(selected).toEqual(navigated ? [{ id: 'title-1', name: 'Training A' }] : []);
    if (navigated) expect(input.getAttribute('aria-expanded')).toBe('false');
  });

  it('allows Tab focus movement when selecting an exact match from a closed dropdown', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    component.onFocus();
    component.onSearchInput({ target: { value: 'Training' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [{ node: { id: 'title-1', value: 'Training' } }],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const input = fixture.nativeElement.querySelector('input') as HTMLInputElement;
    input.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }),
    );
    fixture.detectChanges();
    expect(input.getAttribute('aria-expanded')).toBe('false');

    const tab = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    input.dispatchEvent(tab);
    fixture.detectChanges();

    expect(tab.defaultPrevented).toBe(false);
    expect(selected).toEqual([]);
    exactResults[0].next({ loading: false, data: { refTestTitles: {
      totalCount: 1, edges: [{ node: { id: 'title-1', value: 'Training' } }], pageInfo: { hasNextPage: false },
    } } });
    expect(selected).toEqual([{ id: 'title-1', name: 'Training' }]);
  });

  it('announces a successful title search with no matches', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    component.onFocus();
    component.onSearchInput({ target: { value: 'Missing title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const input = fixture.nativeElement.querySelector('input') as HTMLInputElement;
    const status = fixture.nativeElement.querySelector(
      '#title-autocomplete-empty-results',
    ) as HTMLElement;
    expect(input.getAttribute('aria-expanded')).toBe('true');
    expect(input.getAttribute('aria-controls')).toBe(status.id);
    expect(status.getAttribute('role')).toBe('status');
    expect(status.getAttribute('aria-live')).toBe('polite');
  });

  it('does not offer manual fallback on lookup failure and enables it after a successful no-match', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));

    component.onFocus();
    component.onSearchInput({ target: { value: 'New title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    component.onManualEntry();
    expect(selected).toHaveLength(0);

    results[0].next({ loading: false, error: new Error('lookup failed') });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const failedText = fixture.nativeElement.textContent as string;
    expect(failedText).toContain('Could not search titles.');
    expect(failedText).not.toContain('No existing titles found');
    component.onManualEntry();
    expect(selected).toHaveLength(0);

    (fixture.nativeElement.querySelector('button') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(watch).toHaveBeenCalledTimes(2));
    results[1].next({
      loading: false,
      data: { refTestTitles: { edges: [], totalCount: 0, pageInfo: { hasNextPage: false, endCursor: null } } },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('No existing titles found');
    component.onManualEntry();
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledOnce());
    exactResults[0].next({
      loading: false,
      data: { refTestTitles: { edges: [], totalCount: 0, pageInfo: { hasNextPage: false, endCursor: null } } },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(selected).toEqual([{ name: 'New title' }]);
  });

  it('creates a new title after partial matches but keeps exact-match selection on blur', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));

    component.onFocus();
    component.onSearchInput({ target: { value: 'New title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [{ node: { id: 'partial-title', value: 'A New title for 2026' } }],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    component.onBlur();
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledOnce());
    exactResults[0].next({
      loading: false,
      data: { refTestTitles: { edges: [], totalCount: 0, pageInfo: { hasNextPage: false, endCursor: null } } },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(selected).toEqual([]);
    component.onManualEntry();
    await vi.waitFor(() => expect(selected).toEqual([{ name: 'New title' }]));

    component.onSearchInput({ target: { value: 'Existing title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledTimes(2));
    results[1].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [{ node: { id: 'existing-title', value: 'Existing title' } }],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    component.onBlur();
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledTimes(2));
    exactResults[1].next({ loading: false, data: { refTestTitles: {
      totalCount: 1, edges: [{ node: { id: 'existing-title', value: 'Existing title' } }], pageInfo: { hasNextPage: false },
    } } });
    await vi.waitFor(() =>
      expect(selected).toEqual([
        { name: 'New title' },
        { name: '' },
        { id: 'existing-title', name: 'Existing title' },
      ]),
    );
  });

  it('checks for an exact title before fallback when contains suggestions have more pages', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));

    component.onFocus();
    component.onSearchInput({ target: { value: 'New title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: Array.from({ length: 10 }, (_, index) => ({
            node: { id: `partial-${index}`, value: `New title match ${index}` },
          })),
          pageInfo: { hasNextPage: true, endCursor: 'cursor-10' },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    component.onBlur();
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledOnce());
    expect(selected).toEqual([]);
    expect(fetch).toHaveBeenCalledWith(
      expect.objectContaining({
        variables: { value: 'New title' },
        fetchPolicy: 'no-cache',
        context: { queryDeduplication: false },
      }),
    );

    exactResults[0].next({
      loading: false,
      data: {
        refTestTitles: {
          totalCount: 1, edges: [{ node: { id: 'later-exact-title', value: 'New title' } }],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(selected).toEqual([{ id: 'later-exact-title', name: 'New title' }]);
  });

  it('does not allow fallback when the exact-title lookup fails', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));

    component.onFocus();
    component.onSearchInput({ target: { value: 'New title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [{ node: { id: 'partial-title', value: 'A New title' } }],
          pageInfo: { hasNextPage: true, endCursor: 'cursor-10' },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    component.onBlur();
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledOnce());
    exactResults[0].next({ loading: false, error: new Error('exact lookup failed') });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    await vi.waitFor(() => expect(component.searchError()).toBe(true), { timeout: 2000 });
    expect(component.suggestions()).toEqual([]);
    expect(selected).toEqual([]);
    expect(fixture.nativeElement.textContent).toContain('Could not search titles.');
    expect(fixture.nativeElement.textContent).not.toContain('No existing titles found');

    component.onFocus();
    await new Promise((resolve) => setTimeout(resolve, 350));
    expect(watch).toHaveBeenCalledOnce();
    expect(component.searchError()).toBe(true);
  });

  it('resolves a blurred title after a delayed successful search', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));

    component.onFocus();
    component.onSearchInput({ target: { value: 'Delayed title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    component.onBlur();
    await new Promise((resolve) => setTimeout(resolve, 450));
    expect(selected).toEqual([]);
    expect(fetch).not.toHaveBeenCalled();

    results[0].next({
      loading: false,
      data: {
        refTestTitles: {
          edges: [],
          pageInfo: { hasNextPage: false, endCursor: null },
        },
      },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledOnce());
    expect(selected).toEqual([]);

    exactResults[0].next({
      loading: false,
      data: { refTestTitles: { edges: [], totalCount: 0, pageInfo: { hasNextPage: false, endCursor: null } } },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(selected).toEqual([]);
    component.onManualEntry();
    expect(selected).toEqual([{ name: 'Delayed title' }]);
  });

  it('does not resolve a blurred title when the delayed search fails', async () => {
    const fixture: ComponentFixture<TitleAutocomplete> = TestBed.createComponent(TitleAutocomplete);
    fixture.detectChanges();
    const component = fixture.componentInstance as unknown as ITitleAutocompleteHarness;
    const selected: Array<{ id?: string; name: string }> = [];
    fixture.componentInstance.selectTitle.subscribe((title) => selected.push(title));

    component.onFocus();
    component.onSearchInput({ target: { value: 'Failed title' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    component.onBlur();
    await new Promise((resolve) => setTimeout(resolve, 450));

    results[0].next({ loading: false, error: new Error('lookup failed') });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(selected).toEqual([]);
    expect(fetch).not.toHaveBeenCalled();
    expect(fixture.nativeElement.textContent).toContain('Could not search titles.');
    expect(fixture.nativeElement.textContent).not.toContain('No existing titles found');
  });

  it.each(['Tab', 'Shift+Tab', 'Enter', 'blur'])('requires deliberate selection across pages on %s', async key => {
    const fixture = TestBed.createComponent(TitleAutocomplete);
    const component = fixture.componentInstance;
    const emit = vi.fn();
    component.selectTitle.subscribe(emit);
    fixture.detectChanges();
    component['onFocus']();
    component['onSearchInput']({ target: { value: 'League' } } as unknown as Event);
    await vi.waitFor(() => expect(watch).toHaveBeenCalledOnce());
    const rows = ['one', 'two'].map(id => ({ node: { id, value: 'League' } }));
    results[0].next({ loading: false, data: { refTestTitles: {
      totalCount: 2, edges: rows.slice(0, 1), pageInfo: { hasNextPage: true },
    } } });
    fixture.detectChanges();
    if (key === 'blur') component['onBlur']();
    else component['onKeyDown'](new KeyboardEvent('keydown', {
      key: key.endsWith('Tab') ? 'Tab' : key, shiftKey: key === 'Shift+Tab',
    }));
    await vi.waitFor(() => expect(fetch).toHaveBeenCalledOnce());
    expect(component['selectedTitle']()).toBeNull();
    exactResults[0].next({ loading: false, data: { refTestTitles: {
      totalCount: 2, edges: rows, pageInfo: { hasNextPage: false },
    } } });
    expect(emit).not.toHaveBeenCalled();
    expect(component['ambiguous']()).toBe(true);
    component['onSelectTitle'](rows[1].node);
    component['onSearchInput']({ target: { value: ' League ' } } as unknown as Event);
    expect(component.matches({ id: 'two', name: 'League' })).toBe(true);
    expect(emit).toHaveBeenCalledExactlyOnceWith({ id: 'two', name: 'League' });
  });
});

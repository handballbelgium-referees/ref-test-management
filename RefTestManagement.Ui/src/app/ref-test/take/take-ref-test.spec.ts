import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { Observable, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  GetResultsEmailDelayMinutesGQL,
  GetScoreConfigurationGQL,
} from '../../../../graphql/generated';
import { RefTestFacade } from './state/ref-test.facade';
import { RefTestStore } from './state/ref-test.store';
import { TakeRefTest } from './take-ref-test';

describe('TakeRefTest', () => {
  let component: TakeRefTest;
  let store: { completed: ReturnType<typeof signal<boolean>>; showLeaveDialog: ReturnType<typeof signal<boolean>> };
  let facade: { submit: ReturnType<typeof vi.fn>; flushPendingSave: ReturnType<typeof vi.fn> };

  beforeEach(() => {
    store = {
      completed: signal(false),
      showLeaveDialog: signal(false),
      ...{ startTime: signal(null), currentLanguage: signal('en') },
    } as typeof store;
    facade = { submit: vi.fn(), flushPendingSave: vi.fn() };
    const watch = (data: unknown) => () => ({ valueChanges: of({ data }) });

    TestBed.configureTestingModule({
      imports: [TakeRefTest],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: GetScoreConfigurationGQL, useValue: { watch: watch({ scoreConfiguration: null }) } },
        { provide: GetResultsEmailDelayMinutesGQL, useValue: { watch: watch({ resultsEmailDelayMinutes: 0 }) } },
      ],
    });
    TestBed.overrideComponent(TakeRefTest, {
      set: {
        template: '',
        imports: [],
        providers: [
          { provide: RefTestStore, useValue: store },
          { provide: RefTestFacade, useValue: facade },
        ],
      },
    });
    component = TestBed.createComponent(TakeRefTest).componentInstance;
  });

  afterEach(() => TestBed.resetTestingModule());

  function leave(): { result: boolean[]; sub: { unsubscribe(): void } } {
    const result: boolean[] = [];
    const sub = (component.canDeactivate() as Observable<boolean>).subscribe((v) => result.push(v));
    return { result, sub };
  }

  it('delegates submit to the facade', () => {
    component.submit();
    expect(facade.submit).toHaveBeenCalledOnce();
  });

  it('allows leaving immediately once the test is completed', () => {
    store.completed.set(true);
    expect(component.canDeactivate()).toBe(true);
    expect(store.showLeaveDialog()).toBe(false);
  });

  it('leaves only after the pending answers are saved', () => {
    const save$ = new Subject<boolean>();
    facade.flushPendingSave.mockReturnValue(save$);
    const { result } = leave();
    expect(store.showLeaveDialog()).toBe(true);

    component.confirmLeave();
    expect(component.leaveSavePending()).toBe(true);
    expect(result).toEqual([]);

    save$.next(true);
    expect(result).toEqual([true]);
    expect(store.showLeaveDialog()).toBe(false);
    expect(component.leaveSaveFailed()).toBe(false);
  });

  it.each([
    ['save reports failure', () => of(false)],
    ['save errors', () => throwError(() => new Error('network'))],
  ])('blocks leaving and flags the failure when %s', (_label, save) => {
    facade.flushPendingSave.mockImplementation(save);
    const { result } = leave();
    component.confirmLeave();

    expect(result).toEqual([false]);
    expect(component.leaveSaveFailed()).toBe(true);
    expect(component.leaveSavePending()).toBe(false);
    expect(store.showLeaveDialog()).toBe(false);
  });

  it('stays on the test without saving when leaving is cancelled', () => {
    const { result } = leave();
    component.cancelLeave();
    expect(result).toEqual([false]);
    expect(facade.flushPendingSave).not.toHaveBeenCalled();
  });
});

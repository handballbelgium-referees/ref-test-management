import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { Observable, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  GetScoreConfigurationGQL,
} from '../../../../graphql/generated';
import { RefTestFacade } from './state/ref-test.facade';
import { RefTestStore } from './state/ref-test.store';
import { TakeRefTest } from './take-ref-test';

describe('TakeRefTest', () => {
  let fixture: ComponentFixture<TakeRefTest>;
  let component: TakeRefTest;
  let store: RefTestStore;
  let config: { watch: ReturnType<typeof vi.fn>; fetch: ReturnType<typeof vi.fn> };
  let facade: { submit: ReturnType<typeof vi.fn>; flushPendingSave: ReturnType<typeof vi.fn> };

  beforeEach(() => {
    config = { watch: vi.fn(), fetch: vi.fn() };
    facade = { submit: vi.fn(), flushPendingSave: vi.fn() };

    TestBed.configureTestingModule({
      imports: [TakeRefTest],
      providers: [
        provideRouter([]),
        provideTranslateService({ fallbackLang: 'en' }),
        { provide: GetScoreConfigurationGQL, useValue: config },
      ],
    });
    TestBed.overrideComponent(TakeRefTest, {
      set: {
        providers: [
          RefTestStore,
          { provide: RefTestFacade, useValue: facade },
        ],
      },
    });
    fixture = TestBed.createComponent(TakeRefTest);
    component = fixture.componentInstance;
    store = component.store;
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

  it('resolves a pending navigation without saving if the assessment completes during confirmation', async () => {
    const { result } = leave();
    store.complete({ scoreAvailability: 'PENDING', reviewAvailability: 'PENDING' });
    await fixture.whenStable();
    expect(result).toEqual([true]);
    expect(store.showLeaveDialog()).toBe(false);
    expect(facade.flushPendingSave).not.toHaveBeenCalled();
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

  it('uses the completed snapshot on screen without requesting current scoring settings', async () => {
    const element = fixture.nativeElement as HTMLElement;
    store.complete({
      scoreAvailability: 'RELEASED', reviewAvailability: 'PENDING',
      questionScore: 0, questionTotal: 1, answerScore: 3, answerTotal: 4,
      percentage: 75, scoringOutcome: 'FAILED', passingPercentage: 90,
    });
    await fixture.whenStable();
    expect(element.textContent).toContain('75%');
    expect(element.textContent).toContain('scoring.failed');
    expect(element.textContent).toContain('90%');

    store.reset();
    store.restoreCompletedResult('token', { scoreAvailability: 'RELEASED', percentage: 0, scoringOutcome: 'PASSED', passingPercentage: 0 });
    await fixture.whenStable();
    expect(element.textContent).toContain('scoring.passed');
    expect(element.textContent).not.toContain('90%');
    expect(config.watch).not.toHaveBeenCalled();
    expect(config.fetch).not.toHaveBeenCalled();
  });
});

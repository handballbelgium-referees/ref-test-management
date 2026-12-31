import { registerLocaleData } from '@angular/common';
import localeDe from '@angular/common/locales/de';
import localeFr from '@angular/common/locales/fr';
import localeNl from '@angular/common/locales/nl';
import { TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom } from 'rxjs';
import { beforeEach, describe, expect, it } from 'vitest';
import { LocalizedDate } from './localized-date';

describe('LocalizedDate', () => {
  let pipe: LocalizedDate;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideTranslateService({ lang: 'en' })] });
    pipe = TestBed.runInInjectionContext(() => new LocalizedDate());
  });

  it('uses the Brussels offset at each instant, including the next local day', () => {
    expect(pipe.transform('2027-01-03T22:30:00Z')).toBe('03/01/2027, 23:30');
    expect(pipe.transform('2027-07-03T22:30:00Z', 'short')).toBe('04/07/2027, 00:30');
    expect(pipe.transform(new Date('2027-12-31T23:00:00Z'), 'shortDate')).toBe('01/01/2028');
    expect(pipe.transform(0)).toBe('01/01/1970, 01:00');
    expect(pipe.transform(null)).toBeNull();
    expect(pipe.transform('')).toBeNull();
  });

  it('handles clock changes independently of the device, preserving seconds and punctuation', () => {
    // 02:30 exists in Brussels even on the day the US skips that hour.
    expect(pipe.transform('2027-03-14T01:30:15Z', 'dd/MM/yyyy HH:mm:ss')).toBe('14/03/2027 02:30:15');
    expect(pipe.transform('2027-03-28T01:00:01Z', 'dd/MM/yyyy, HH:mm:ss')).toBe('28/03/2027, 03:00:01');
    expect(pipe.transform('2027-10-31T00:30:00Z')).toBe('31/10/2027, 02:30');
    expect(pipe.transform('2027-10-31T01:30:00Z')).toBe('31/10/2027, 02:30');
  });

  it('localizes time and calendar dates without shifting date-only metadata', async () => {
    const translate = TestBed.inject(TranslateService);
    const instant = new Date('2027-07-03T22:30:15Z');
    for (const [language, data, month] of [
      ['en', null, 'July'], ['fr', localeFr, 'juillet'], ['nl', localeNl, 'juli'], ['de', localeDe, 'Juli'],
    ] as const) {
      if (data) registerLocaleData(data, language + '-BE');
      await firstValueFrom(translate.use(language));
      const time = new Intl.DateTimeFormat(language, { timeStyle: 'medium', timeZone: 'UTC' });
      expect(pipe.transform(instant, 'mediumTime')).toBe(time.format(new Date('2027-07-04T00:30:15Z')));
      expect(pipe.transform(instant, 'longDate')).toContain(month);
      expect(pipe.transform(instant, 'longDate')).toBe(pipe.transform('2027-07-04', 'longDate'));
      expect(pipe.transform('2027-07-03', 'longDate')).toContain('3');
      expect(pipe.transform('2027-07-03', 'shortDate')).toBe('03/07/2027');
    }
  });
});

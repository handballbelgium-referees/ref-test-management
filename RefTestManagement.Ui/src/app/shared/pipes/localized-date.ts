import { formatDate } from '@angular/common';
import { computed, inject, Pipe, PipeTransform } from '@angular/core';
import { TranslateService } from '@ngx-translate/core';
import { brusselsTimeZone, offsetAt, parseTimestamp } from '../utils/brussels-time';

// Numeric timestamps share the same day/month order and 24-hour clock in all four languages.
const numericDate = new Intl.DateTimeFormat('en-GB', {
  timeZone: brusselsTimeZone, day: '2-digit', month: '2-digit', year: 'numeric',
});
const numericTime = new Intl.DateTimeFormat('en-GB', {
  timeZone: brusselsTimeZone, timeStyle: 'medium', hourCycle: 'h23',
});

@Pipe({
  name: 'localizedDate',
  pure: false, // Makes pipe impure so it updates when language changes
})
export class LocalizedDate implements PipeTransform {
  private readonly translate = inject(TranslateService);
  private readonly mediumTime = computed(() => new Intl.DateTimeFormat(this.translate.currentLang() || 'en', {
    timeZone: brusselsTimeZone, timeStyle: 'medium',
  }));

  transform(value: Date | string | number | null | undefined, format = 'short'): string | null {
    if (value == null || value === '') return null;

    // A date without a time (e.g. a privacy notice's effective date) is already a calendar day.
    const dateOnly = typeof value === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(value);
    const instant = typeof value === 'string' ? parseTimestamp(value) : Number(value);
    if (!Number.isFinite(instant)) return null;

    switch (format) {
      case 'shortDate':
        return numericDate.format(instant);
      case 'short':
        return numericDate.format(instant) + ', ' + numericTime.format(instant).slice(0, 5);
      case 'dd/MM/yyyy HH:mm:ss':
      case 'dd/MM/yyyy, HH:mm:ss':
        return numericDate.format(instant) + (format.includes(',') ? ', ' : ' ') + numericTime.format(instant);
      case 'mediumTime':
        return this.mediumTime().format(instant);
      default: {
        const locale = (this.translate.currentLang() || 'en') + '-BE';
        return dateOnly
          ? formatDate(value, format, locale)
          : formatDate(instant, format, locale, offsetAt(instant));
      }
    }
  }
}

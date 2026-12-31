import { Component, computed, input, output } from '@angular/core';
import { Datepicker } from '../datepicker/datepicker';
import { TimePicker } from './components/time-picker/time-picker';

/**
 * Datetime picker that combines the existing Datepicker (date part)
 * with a TimePicker dropdown (time part).
 *
 * Emits a local date and time ("YYYY-MM-DDTHH:mm", optionally with seconds) on change,
 * or an empty string when the date is cleared.
 *
 * Usage:
 *   <app-datetime-picker [value]="isoString" (valueChange)="onDateTimeChange($event)" />
 */
@Component({
  selector: 'app-datetime-picker',
  imports: [Datepicker, TimePicker],
  templateUrl: './datetime-picker.html',
})
export class DatetimePicker {
  /** Current local date and time, or empty. */
  readonly value = input<string>('');
  readonly dateLabel = input<string>('');
  readonly timeLabel = input<string>('');

  /** A non-empty accessible label enables whole-second precision. */
  readonly secondsLabel = input('');
  readonly valueChange = output<string>();

  protected readonly seconds = Array.from({ length: 60 }, (_, i) => String(i).padStart(2, '0'));
  protected readonly secondValue = computed(() => this.value().slice(17, 19) || '00');

  /** The date portion as "YYYY-MM-DD" derived from the input value. */
  protected readonly dateValue = computed(() => {
    const v = this.value();
    return v ? v.split('T')[0] : '';
  });

  /** "HH:mm" string for the TimePicker, derived from the input value. */
  protected readonly timeValue = computed(() => {
    const v = this.value();
    if (!v || !v.includes('T')) return '00:00';
    const [hh, mm] = (v.split('T')[1] ?? '00:00').split(':');
    return `${(hh ?? '00').padStart(2, '0')}:${(mm ?? '00').padStart(2, '0')}`;
  });

  /**
   * Called when the Datepicker emits a value (full ISO string or empty).
   * Extracts the local YYYY-MM-DD to avoid UTC offset surprises.
   */
  protected onDateChange(isoString: string): void {
    if (!isoString) {
      this.valueChange.emit('');
      return;
    }
    const d = new Date(isoString);
    const localDate = [
      d.getFullYear(),
      String(d.getMonth() + 1).padStart(2, '0'),
      String(d.getDate()).padStart(2, '0'),
    ].join('-');
    this.emit(localDate, this.timeValue());
  }

  /** Called when the TimePicker emits an updated "HH:mm" value. */
  protected onTimeChange(time: string): void {
    const date = this.dateValue();
    if (!date) return;
    this.emit(date, time);
  }

  protected onSecondChange(seconds: string): void {
    this.emit(this.dateValue(), this.timeValue(), seconds);
  }

  private emit(date: string, time: string, seconds = this.secondValue()): void {
    const next = date + 'T' + time + (this.secondsLabel() ? ':' + seconds : '');
    // An unchanged blur must not clear an explicit offset for a repeated local hour.
    const current = this.value();
    if (next !== current && !(this.secondsLabel() && current.length === 16 && next === current + ':00')) {
      this.valueChange.emit(next);
    }
  }

  /** Called when the TimePicker clear button is pressed — clears the entire datetime value. */
  protected onTimeClear(): void {
    this.valueChange.emit('');
  }
}

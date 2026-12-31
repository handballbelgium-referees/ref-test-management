import {
  afterNextRender, Component, computed, effect, ElementRef, inject, input, output, signal, viewChild,
} from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { PreviewApplicationSettingsMutation, SettingImpact } from '../../../graphql/generated';
import { type SettingEntry, settingLabel, settingValue } from './settings-catalog';

type Review = PreviewApplicationSettingsMutation['previewApplicationSettings'];
type Change = Review['changes'][number];
type Row = { entry: SettingEntry; change: Change };

@Component({
  imports: [TranslatePipe],
  selector: 'app-settings-preview',
  templateUrl: './settings-preview.html',
})
export class SettingsPreview {
  readonly review = input.required<Review>();
  readonly entries = input.required<readonly SettingEntry[]>();
  readonly busy = input.required<boolean>();
  readonly confirmed = output<void>();
  readonly dismissed = output<void>();

  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private readonly translate = inject(TranslateService);
  private readonly deadline = computed(() => Date.parse(this.review().expiresAtUtc ?? ''));
  protected readonly expired = signal(false);
  protected readonly submitted = signal(false);
  protected readonly label = settingLabel;
  protected readonly time = computed(() => {
    if (!Number.isFinite(this.deadline())) return '';
    return new Intl.DateTimeFormat(this.translate.currentLang() || 'en', {
      timeZone: 'Europe/Brussels', timeStyle: 'medium',
    }).format(this.deadline());
  });
  protected readonly groups = computed(() => {
    const { changes, confirmation, errorCode } = this.review();
    if (!confirmation || errorCode || !changes.length) return null;
    const groups = new Map<SettingImpact, Row[]>();
    const seen = new Set<Change['id']>();
    for (const change of changes) {
      const entry = this.entries().find(row => row.id === change.id);
      // Never offer confirmation for a partial review or display protected configuration.
      if (!entry || seen.has(change.id) || entry.source === 'LOCKED' ||
          (entry.access !== 'LIVE' && entry.access !== 'RESTART')) return null;
      seen.add(change.id);
      const rows = groups.get(change.impact) ?? [];
      rows.push({ entry, change });
      groups.set(change.impact, rows);
    }
    return Array.from(groups, ([impact, rows]) => ({ impact, rows }));
  });

  constructor() {
    afterNextRender(() => this.dialog().nativeElement.showModal?.());
    effect(onCleanup => {
      const remaining = this.deadline() - Date.now();
      this.expired.set(!(remaining > 0));
      if (remaining > 0) {
        const timer = setTimeout(() => this.expired.set(true), remaining);
        onCleanup(() => clearTimeout(timer));
      }
    });
  }

  protected format(entry: SettingEntry, value: Change['projected']): string {
    return settingValue(entry, value, key => this.translate.instant(key));
  }

  protected dismiss(event?: Event): void {
    event?.preventDefault();
    if (this.busy() || this.submitted()) return;
    // Release the native focus trap before the page restores focus to Review.
    this.dialog().nativeElement.close?.();
    this.dismissed.emit();
  }

  protected confirm(): void {
    if (this.busy() || this.submitted() || this.expired() || !this.groups()) return;
    // Background tabs can delay timers until after the user returns.
    if (!(this.deadline() > Date.now())) {
      this.expired.set(true);
      return;
    }
    this.submitted.set(true);
    this.confirmed.emit();
  }
}

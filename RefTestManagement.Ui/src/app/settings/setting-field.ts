import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { ApplicationSettingChangeInput, GetApplicationSettingsQuery, PublicationMode } from '../../../graphql/generated';
import { type FeatureQueues, featureStatus, SettingEntry, settingHelp, settingLabel, settingValue } from './settings-catalog';
import { FeatureImpact } from './feature-impact';

const units = [
  { name: 'days', seconds: 86400, max: 3650 },
  { name: 'hours', seconds: 3600, max: 23 },
  { name: 'minutes', seconds: 60, max: 59 },
  { name: 'seconds', seconds: 1, max: 59 },
] as const;

@Component({
  selector: 'app-setting-field',
  imports: [TranslatePipe, FeatureImpact],
  templateUrl: './setting-field.html',
  host: { class: 'block border-t border-neutral-200' },
})
export class SettingField {
  readonly entry = input.required<SettingEntry>();
  readonly entries = input<readonly SettingEntry[]>([]);
  readonly queues = input<FeatureQueues>(null);
  readonly hosts = input.required<GetApplicationSettingsQuery['applicationSettings']['hosts']>();
  readonly editable = input(false);
  readonly requiredLanguage = input('en');
  readonly change = input<ApplicationSettingChangeInput>();
  readonly issue = input<string | null>(null);
  readonly edited = output<ApplicationSettingChangeInput | null>();
  private readonly translate = inject(TranslateService);
  protected readonly label = computed(() => settingLabel(this.entry()));
  protected readonly help = computed(() => settingHelp(this.entry()));
  protected readonly featureStatus = featureStatus;
  protected readonly canEdit = computed(() => {
    const row = this.entry();
    return this.editable() && this.hosts().canEdit && row.id !== null && row.source !== 'LOCKED' &&
      row.kind !== 'READ_ONLY' && (row.access === 'LIVE' || row.access === 'RESTART');
  });
  protected readonly fieldId = computed(() => 'setting-' + this.entry().id);
  protected readonly errorId = computed(() => this.issue() ? this.fieldId() + '-error' : null);
  protected readonly observed = computed(() => {
    const { id } = this.entry();
    return id === 'BATCH_SIZE' ? this.hosts().activeBatchSize : this.hosts().activePollingIntervalSeconds;
  });

  protected readonly draft = computed<SettingEntry['effective']>(() => {
    const change = this.change();
    if (!change) return this.entry().effective;
    if (change.operation === 'RESET') return this.entry().inherited;
    return {
      number: change.number ?? null, flag: change.flag ?? null,
      languages: change.languages ?? null, mode: change.mode ?? null,
    };
  });
  protected readonly pinned = computed(() => {
    const value = this.draft();
    const inherited = this.entry().inherited;
    return this.change()?.operation === 'SET' && !!value && !!inherited &&
      value.number === inherited.number && value.flag === inherited.flag && value.mode === inherited.mode &&
      JSON.stringify(value.languages) === JSON.stringify(inherited.languages);
  });

  protected readonly modes = computed<PublicationMode[]>(() => {
    switch (this.entry().id) {
      case 'SESSION_SCORE': return ['IMMEDIATE', 'SESSION_CLOSE', 'MANUAL'];
      case 'SESSION_REVIEW': return ['SESSION_CLOSE', 'MANUAL'];
      default: return ['IMMEDIATE', 'MANUAL'];
    }
  });
  protected readonly enabled = computed(() => this.draft()?.languages ?? []);
  protected readonly languages = computed(() => [
    ...this.enabled(), ...['en', 'nl', 'fr', 'de'].filter(language => !this.enabled().includes(language)),
  ]);
  protected readonly units = units;
  // Keep the other three parts while one duration input is empty or out of range.
  protected readonly parts = linkedSignal<number | null, (number | null)[]>({
    source: () => this.draft()?.number ?? null,
    computation: (seconds, previous) => seconds === null ? previous?.value ?? units.map(() => null)
      : units.map(unit => unit.name === 'days' ? Math.floor(seconds / unit.seconds)
        : Math.floor(seconds / unit.seconds) % (unit.max + 1)),
  });

  protected set(value: Omit<ApplicationSettingChangeInput, 'id' | 'operation'>): void {
    const id = this.entry().id;
    if (id && this.canEdit()) this.edited.emit({ id, operation: 'SET', ...value });
  }

  protected setUnit(index: number, number: number): void {
    const parts = [...this.parts()];
    parts[index] = Number.isFinite(number) ? number : null;
    this.parts.set(parts);
    const valid = parts.every((part, i) => part !== null && Number.isInteger(part) && part >= 0 && part <= units[i].max);
    this.set({ number: valid ? parts.reduce<number>((total, part, i) => total + (part ?? 0) * units[i].seconds, 0) : null });
  }

  protected selectMode(value: string): void {
    const mode = this.modes().find(mode => mode === value);
    if (mode) this.set({ mode });
  }

  protected toggle(language: string, checked: boolean): void {
    const languages = this.enabled();
    if (!checked && (language === this.requiredLanguage() || languages.length < 2)) return;
    this.set({ languages: checked ? [...languages, language] : languages.filter(code => code !== language) });
  }

  protected move(index: number, delta: number): void {
    const languages = [...this.enabled()];
    const target = index + delta;
    if (target < 0 || target >= languages.length) return;
    [languages[index], languages[target]] = [languages[target], languages[index]];
    this.set({ languages });
  }

  protected pin(): void {
    const value = this.entry().effective;
    if (!value) return;
    switch (this.entry().kind) {
      case 'BOOLEAN': this.set({ flag: value.flag }); break;
      case 'NUMBER': this.set({ number: value.number }); break;
      case 'PUBLICATION': this.set({ mode: value.mode }); break;
      case 'LANGUAGES': this.set({ languages: value.languages }); break;
    }
  }

  protected format(value: SettingEntry['effective']): string {
    return settingValue(this.entry(), value, key => this.translate.instant(key));
  }
}

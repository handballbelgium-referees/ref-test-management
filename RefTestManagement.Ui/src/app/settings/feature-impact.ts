import { Component, computed, inject, input } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { SettingId } from '../../../graphql/generated';
import { type FeatureQueues, type FeatureState, featureStatus, type SettingEntry, settingLabel } from './settings-catalog';

@Component({
  imports: [TranslatePipe],
  selector: 'app-feature-impact',
  templateUrl: './feature-impact.html',
  host: { class: 'block space-y-2 text-sm text-neutral-700 wrap-anywhere' },
})
export class FeatureImpact {
  readonly state = input.required<FeatureState>();
  readonly before = input<FeatureState>();
  readonly entries = input.required<readonly SettingEntry[]>();
  readonly queues = input<FeatureQueues>(null);

  private readonly translate = inject(TranslateService);
  protected readonly status = featureStatus;
  protected readonly dependencies = computed(() => {
    const locale = this.translate.currentLang() || 'en';
    const { requires, anyOf, blockedBy, configured } = this.state();
    const name = (id: SettingId): string => {
      const row = this.entries().find(entry => entry.id === id && entry.feature);
      return this.translate.instant(row ? settingLabel(row) : 'settingsCatalog.unknown');
    };
    const list = (items: string[], type: 'conjunction' | 'disjunction' = 'conjunction') =>
      items.length < 2 ? items[0] ?? '' : new Intl.ListFormat(locale, { type }).format(items);
    const missing = blockedBy.filter(id => !anyOf.includes(id)).map(name);
    const alternatives = blockedBy.filter(id => anyOf.includes(id)).map(name);
    if (alternatives.length) missing.push(list(alternatives, 'disjunction'));
    return {
      requires: list(requires.map(name)),
      anyOf: list(anyOf.map(name), 'disjunction'),
      blockedBy: configured ? list(missing) : '',
    };
  });

  protected readonly estimate = computed(() => {
    const queues = this.queues();
    const counts = queues?.categories.find(item => item.id === this.state().queueId);
    if (!queues || !counts) return null;
    const instant = Date.parse(queues.observedAtUtc);
    if (!Number.isFinite(instant)) return null;
    const time = new Intl.DateTimeFormat(this.translate.currentLang() || 'en', {
      timeZone: 'Europe/Brussels', dateStyle: 'short', timeStyle: 'long',
    }).format(instant);
    return { counts, time };
  });
}

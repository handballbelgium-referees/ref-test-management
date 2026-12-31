import type { GetApplicationSettingsQuery } from '../../../graphql/generated';

export type SettingEntry = GetApplicationSettingsQuery['applicationSettings']['entries'][number];
export type FeatureState = NonNullable<SettingEntry['feature']>;
export type FeatureQueues = GetApplicationSettingsQuery['applicationSettings']['queues'];
type Translate = (key: string) => string;

export interface SettingGroup {
  id: string;
  label: string;
  entries: SettingEntry[];
}

// Keep deployment sections together by task. New sections can opt into the same renderer
// simply by supplying a group and translations, without adding an empty placeholder here.
const sections: Record<string, string[]> = {
  exams: ['Score', 'PublicationDefaults'],
  features: ['Features'],
  languages: ['Language'],
  messages: ['Email', 'Report'],
  workers: ['RefTestExpiration', 'BackgroundJob'],
  operations: ['Hosting', 'State', 'RulesQuestions', 'Logging', 'ApplicationSettings'],
  privacy: ['Privacy', 'PrivacyChallenge', 'AuditLog'],
  protected: ['ConnectionStrings', 'Redis', 'Identity', 'Azure', 'GraphQlLimits', 'ForwardedHeaders'],
};

function groupId(entry: SettingEntry): string {
  if (entry.access === 'SECRET') return 'protected';
  if (entry.id === 'EXPIRATION_IF_NOT_STARTED') return 'exams';
  return Object.keys(sections).find(id => sections[id].includes(entry.group)) ?? entry.group;
}

export function settingLabel(entry: SettingEntry): string {
  return 'settingsCatalog.label.' + entry.key.replace(/[:.]/g, '_');
}

export function featureStatus(state: FeatureState): string {
  if (!state.configured) return 'settingsFeatures.off';
  return state.available ? 'settingsFeatures.available' : 'settingsFeatures.blocked';
}

export function settingHelp(entry: SettingEntry): string {
  if (entry.access === 'SECRET') return 'settingsCatalog.help.secret';
  if (entry.access === 'FIXED') return 'settingsCatalog.help.correct';
  if (entry.group === 'BackgroundJob' && entry.access === 'IMPACT') return 'settingsCatalog.help.cleanup';
  return 'settingsCatalog.help.' + (entry.id ?? entry.group);
}

function searchable(text: string): string {
  return text.toLowerCase().normalize('NFKD').replace(/[^\p{L}\p{N}]+/gu, '');
}

export function settingGroups(entries: readonly SettingEntry[], search: string, t: Translate): SettingGroup[] {
  const query = searchable(search);
  const groups = new Map<string, SettingEntry[]>(Object.keys(sections).map(id => [id, []]));
  for (const entry of entries) {
    const id = groupId(entry);
    // Search metadata only. Inherited, current and pending values never enter the index.
    if (query && ![
      entry.key, entry.group, entry.id, t('settingsCatalog.group.' + id), t(settingLabel(entry)),
      t(settingHelp(entry)), t('settingsCatalog.access.' + entry.access),
      entry.feature && t('settingsFeatures.subgroup.' + entry.feature.subgroup),
      entry.source && t('settingsCatalog.source.' + entry.source),
    ].some(text => text && searchable(text).includes(query))) continue;

    const rows = groups.get(id);
    if (rows) rows.push(entry);
    else groups.set(id, [entry]);
  }
  return Array.from(groups, ([id, entries]) => ({ id, label: t('settingsCatalog.group.' + id), entries }))
    .filter(group => group.entries.length > 0);
}

function duration(seconds: number, t: Translate): string {
  const parts: string[] = [];
  for (const [unit, size] of [['days', 86400], ['hours', 3600], ['minutes', 60], ['seconds', 1]] as const) {
    const count = Math.floor(seconds / size);
    if (count) parts.push(count + ' ' + t('settingsCatalog.unit.' + unit));
    seconds %= size;
  }
  return parts.join(' ');
}

export function settingValue(entry: SettingEntry, value: SettingEntry['effective'], t: Translate): string {
  if (entry.access === 'FIXED') return '+1 ' + t('settingsCatalog.unit.point');
  if (entry.access !== 'LIVE' && entry.access !== 'RESTART') return t('settingsCatalog.access.' + entry.access);
  if (value?.flag != null) return t('settingsCatalog.boolean.' + value.flag);
  if (value?.mode) return t('settingsCatalog.mode.' + value.mode);
  if (value?.languages) return value.languages.map(language => t('settingsCatalog.language.' + language)).join(', ');
  if (value?.number == null) return t('settingsCatalog.unknown');
  if (entry.id === 'EXPIRATION_IF_NOT_STARTED') return duration(value.number, t);
  if (!entry.unit) return String(value.number);
  const unit = Math.abs(value.number) === 1 && (entry.unit === 'points' || entry.unit === 'jobs')
    ? entry.unit.slice(0, -1) : entry.unit;
  return value.number + ' ' + t('settingsCatalog.unit.' + unit);
}

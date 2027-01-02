import { describe, expect, it } from 'vitest';
import de from '../../../public/i18n/de.json';
import en from '../../../public/i18n/en.json';
import fr from '../../../public/i18n/fr.json';
import nl from '../../../public/i18n/nl.json';
import { settingGroups, settingHelp, settingLabel, settingValue, type SettingEntry } from './settings-catalog';

const empty = { number: null, flag: null, mode: null, languages: null };
const score: SettingEntry = {
  feature: null,
  key: 'ScoreConfiguration:PassingPercentage', group: 'Score', access: 'LIVE', consumer: 'API',
  id: 'PASSING_PERCENTAGE', kind: 'NUMBER', minimum: 0, maximum: 100, unit: 'percent',
  impact: 'NEW_EXAMS', source: 'LOCKED', inheritedSource: 'FILE', hasOverride: true,
  effective: { ...empty, number: 80 }, inherited: { ...empty, number: 80 },
};

const messages: Record<string, string> = {
  'settingsCatalog.group.exams': 'Examens',
  'settingsCatalog.group.Tools': 'Outils',
  'settingsCatalog.group.features': 'Fonctionnalités',
  'settingsFeatures.subgroup.Creation': 'Création des examens',
  'settingsCatalog.label.Features_Templates': 'Modèles de test',
  'settingsFeatures.subgroup.Delivery': 'Envois différés',
  'settingsCatalog.label.ScoreConfiguration_PassingPercentage': 'Seuil de réussite',
  'settingsCatalog.label.Tools_Enabled': 'Outils disponibles',
  'settingsCatalog.source.LOCKED': 'Verrouillé',
  'settingsCatalog.access.SECRET': 'Protégé',
  'settingsCatalog.unit.days': 'j',
  'settingsCatalog.unit.hours': 'h',
  'settingsCatalog.unit.minutes': 'min',
  'settingsCatalog.unit.seconds': 's',
  'settingsCatalog.unit.percent': '%',
  'settingsCatalog.unit.job': 'tâche',
  'settingsCatalog.unit.jobs': 'tâches',
  'settingsCatalog.boolean.false': 'Désactivé',
  'settingsCatalog.mode.SESSION_CLOSE': 'À la clôture',
  'settingsCatalog.language.nl': 'Néerlandais',
  'settingsCatalog.language.fr': 'Français',
};
const t = (key: string) => messages[key] ?? key;

describe('settings catalog', () => {
  it.each([
    ['en', en], ['nl', nl], ['fr', fr], ['de', de],
  ] as const)('finds both deployment approvals without exposing their values in %s', (_, locale) => {
    const labels = locale.settingsCatalog.label;
    const entries = ['ApplicationOrigin', 'LogoOrigin'].map((field): SettingEntry => ({
      ...score, key: 'EmailTrust:' + field, group: 'Email', id: null, kind: 'READ_ONLY',
      access: 'STATUS', source: null, inheritedSource: null, effective: null, inherited: null,
    }));
    const names = [labels.EmailTrust_ApplicationOrigin, labels.EmailTrust_LogoOrigin];
    expect(new Set(names).size).toBe(2);
    const translate = (key: string) => names[entries.findIndex(row => settingLabel(row) === key)] ?? t(key);
    entries.forEach((entry, index) => {
      expect(names[index].trim()).not.toBe('');
      expect(settingGroups(entries, names[index], translate)[0].entries).toEqual([entry]);
      expect(settingValue(entry, { ...empty, languages: ['private'] }, translate)).toBe('settingsCatalog.access.STATUS');
    });
  });

  it.each([
    ['en', en], ['nl', nl], ['fr', fr], ['de', de],
  ] as const)('labels both participant group switches independently in %s', (_, locale) => {
    const { label, help } = locale.settingsCatalog;
    expect(label.Features_ManageParticipantGroups.trim()).not.toBe('');
    expect(label.Features_ImportParticipantGroups.trim()).not.toBe('');
    expect(label.Features_ManageParticipantGroups).not.toBe(label.Features_ImportParticipantGroups);
    expect(help.FEATURE_MANAGE_PARTICIPANT_GROUPS.trim()).not.toBe('');
    expect(help.FEATURE_IMPORT_PARTICIPANT_GROUPS.trim()).not.toBe('');
    expect(help.FEATURE_MANAGE_PARTICIPANT_GROUPS).not.toBe(help.FEATURE_IMPORT_PARTICIPANT_GROUPS);
  });

  it('finds the disabled template control by creation group, translated name or stable key', () => {
    const row: SettingEntry = {
      ...score, key: 'Features:Templates', id: 'FEATURE_TEMPLATES', group: 'Features', kind: 'BOOLEAN',
      minimum: null, maximum: null, unit: null, source: 'CODE', inheritedSource: 'CODE', hasOverride: false,
      effective: { ...empty, flag: false }, inherited: { ...empty, flag: false }, impact: 'FEATURE',
      feature: {
        subgroup: 'Creation', timing: 'CREATION', existing: 'KEEP_POLICIES', queue: 'UNCHANGED', queueId: null,
        configured: false, available: false, requires: [], blockedBy: [],
        anyOf: ['FEATURE_CREATE_STANDALONE', 'FEATURE_CREATE_SESSIONS'],
      },
    };
    for (const search of ['creation des examens', 'modeles', 'Features:Templates']) {
      expect(settingGroups([score, row], search, t)).toEqual([
        { id: 'features', label: 'Fonctionnalités', entries: [row] },
      ]);
    }
    expect(settingHelp(row)).toBe('settingsCatalog.help.FEATURE_TEMPLATES');
  });

  it('searches feature subgroups without indexing their configured values', () => {
    const row: SettingEntry = {
      ...score, id: 'FEATURE_DISPATCH_RESULTS', group: 'Features', key: 'Features:DispatchResults',
      kind: 'BOOLEAN', impact: 'FEATURE', effective: { ...empty, flag: false },
      feature: {
        subgroup: 'Delivery', timing: 'DISPATCH', existing: 'KEEP_RELEASES', queue: 'HOLD_AND_REVALIDATE',
        queueId: 'FEATURE_DISPATCH_RESULTS', configured: false, available: false, requires: [], anyOf: [], blockedBy: [],
      },
    };
    expect(settingGroups([score, row], 'envois differes', t)).toEqual([
      { id: 'features', label: 'Fonctionnalités', entries: [row] },
    ]);
    expect(settingGroups([row], 'Désactivé', t)).toEqual([]);
    expect(settingHelp(row)).toBe('settingsCatalog.help.FEATURE_DISPATCH_RESULTS');
    expect(settingLabel(row)).toBe('settingsCatalog.label.Features_DispatchResults');
  });

  it.each(['SEUIL DE REUSSITE', 'ScoreConfiguration:PassingPercentage', 'passing percentage', 'verrouillé', 'examens'])(
    'matches localized or canonical metadata for %s', search => {
      expect(settingGroups([score], search, t)).toEqual([{ id: 'exams', label: 'Examens', entries: [score] }]);
    },
  );

  it('uses the same grouping and search for an additional Boolean section without leaving empty headings', () => {
    const tools: SettingEntry = {
      ...score, key: 'Tools:Enabled', group: 'Tools', kind: 'BOOLEAN', id: 'NEGATIVE_SCORE',
      minimum: null, maximum: null, unit: null, effective: { ...empty, flag: false },
    };
    expect(settingGroups([tools, score], '', t).map(group => group.id)).toEqual(['exams', 'Tools']);
    expect(settingGroups([tools, score], 'disponibles', t)).toEqual([{ id: 'Tools', label: 'Outils', entries: [tools] }]);
    expect(settingValue(tools, tools.effective, t)).toBe('Désactivé');
    expect(settingGroups([score], 'outils', t)).toEqual([]);
    expect(settingGroups([], '', t)).toEqual([]);
  });

  it('keeps start validity with exam defaults and represents the full duration, including seconds', () => {
    const validity: SettingEntry = {
      ...score, key: 'RefTestExpirationConfiguration:ExpirationIfNotStarted', group: 'RefTestExpiration',
      id: 'EXPIRATION_IF_NOT_STARTED', unit: 'seconds', effective: { ...empty, number: 90123 },
    };
    expect(settingGroups([validity], '', t)[0].id).toBe('exams');
    expect(settingValue(validity, validity.effective, t)).toBe('1 j 1 h 2 min 3 s');
    expect(settingHelp(validity)).toBe('settingsCatalog.help.EXPIRATION_IF_NOT_STARTED');
  });

  it('keeps a literal dot in the canonical logging key searchable without nesting translation keys', () => {
    const log: SettingEntry = {
      ...score, key: 'Logging:LogLevel:Microsoft.AspNetCore', group: 'Logging', id: null, access: 'STATUS',
    };
    expect(settingLabel(log)).toBe('settingsCatalog.label.Logging_LogLevel_Microsoft_AspNetCore');
    expect(settingGroups([log], 'Microsoft.AspNetCore', t)[0].id).toBe('operations');
    expect(settingHelp(log)).toBe('settingsCatalog.help.Logging');
  });

  it('renders only the safe classification and never searches data returned for an external setting', () => {
    const raw = { ...empty, languages: ['unexpected-value'] };
    const secret: SettingEntry = {
      ...score, key: 'EmailConfiguration:BrevoApiKey', group: 'Email', id: null, kind: 'READ_ONLY',
      access: 'SECRET', source: null, inheritedSource: null, effective: raw, inherited: raw,
    };
    expect(settingGroups([secret], 'unexpected-value', t)).toEqual([]);
    expect(settingGroups([secret], 'BrevoApiKey', t)[0].id).toBe('protected');
    expect(settingValue(secret, raw, t)).toBe('Protégé');
    expect(settingHelp(secret)).toBe('settingsCatalog.help.secret');
    for (const access of ['STATUS', 'DEPLOY', 'IMPACT'] as const) {
      expect(settingValue({ ...secret, access }, raw, t)).toBe('settingsCatalog.access.' + access);
    }
  });

  it('formats zero, restart values, publication modes and ordered languages in the selected locale', () => {
    const batch: SettingEntry = { ...score, id: 'BATCH_SIZE', access: 'RESTART', unit: 'jobs' };
    expect(settingValue(score, { ...empty, number: 0 }, t)).toBe('0 %');
    expect(settingValue(batch, { ...empty, number: 1 }, t)).toBe('1 tâche');
    expect(settingValue(batch, { ...empty, number: 2 }, t)).toBe('2 tâches');
    expect(settingValue({ ...score, kind: 'PUBLICATION' }, { ...empty, mode: 'SESSION_CLOSE' }, t)).toBe('À la clôture');
    expect(settingValue({ ...score, kind: 'LANGUAGES' }, { ...empty, languages: ['nl', 'fr'] }, t))
      .toBe('Néerlandais, Français');
  });
});

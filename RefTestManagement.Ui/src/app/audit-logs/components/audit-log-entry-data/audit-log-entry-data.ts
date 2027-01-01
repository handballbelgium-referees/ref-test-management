import { Component, computed, inject, input } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { TranslateService } from '@ngx-translate/core';
import { map, startWith } from 'rxjs';
import { LocalizedDate } from '../../../shared/pipes/localized-date';
import { ParsedChange } from '../../types';

const templateFields = [
  'Name', 'Questions', 'Duration', 'Invitations', 'Results', 'Scoring', 'Publication', 'Retirement',
] as const;

// Group events carry no free text. Their badge, stream and version are already
// displayed by the row. Validate the reason before showing only the affected count.
function groupChanges(data: Record<string, unknown>): ParsedChange[] {
  const { groupId, revision, reason, count } = data;
  if (
    typeof groupId !== 'string' || !groupId.trim() ||
    typeof revision !== 'number' || !Number.isSafeInteger(revision) || revision < 1 ||
    typeof count !== 'number' || !Number.isSafeInteger(count) || count < 0
  ) return [];

  switch (reason) {
    case 'Created':
    case 'Renamed':
      if (count !== 0) return [];
      break;
    case 'Added':
    case 'Corrected':
    case 'Renewed':
    case 'Removed':
    case 'Expired':
      if (count !== 1) return [];
      break;
    case 'Withdrawn':
      if (count === 0) return [];
      break;
    case 'Retired':
      break;
    default:
      return [];
  }
  return [{ property: 'groupMembersAffected', value: count }];
}

@Component({
  selector: 'app-audit-log-entry-data',
  providers: [LocalizedDate],
  templateUrl: './audit-log-entry-data.html',
  host: { class: 'contents' },
})
export class AuditLogEntryData {
  private readonly _localizedDate = inject(LocalizedDate);
  private readonly _translate = inject(TranslateService);

  private readonly _lang = toSignal(
    this._translate.onLangChange.pipe(
      map((e) => e.lang),
      startWith(this._translate.getCurrentLang()),
    ),
  );

  readonly data = input.required<string>();

  protected readonly parsedChanges = computed<ParsedChange[]>(() => {
    this._lang(); // track language so labels re-render on language switch
    try {
      const obj = JSON.parse(this.data()) as Record<string, unknown>;
      if (!obj || typeof obj !== 'object' || Array.isArray(obj)) return [];
      const keys = Object.keys(obj).map(key => key.toLowerCase());
      if (keys.includes('groupid') || (keys.includes('reason') && keys.includes('revision'))) {
        return groupChanges(obj);
      }
      if (Object.hasOwn(obj, 'templateId')) {
        // The surrounding row already shows stream ID and version. Only display known
        // change categories, even if a future payload unexpectedly includes values.
        const fields = obj['fields'];
        if (!Array.isArray(fields)) return [];
        const categories = templateFields
          .filter(field => fields.includes(field))
          .map(field => this._translate.instant('audit-logs.templateField.' + field));
        return categories.length ? [{ property: 'templateFields', value: categories.join(', ') }] : [];
      }
      return Object.entries(obj)
        .map(([property, value]) => ({ property, value }))
        .filter(({ value }) => value !== null && value !== undefined);
    } catch {
      return [];
    }
  });

  protected formatLabel(key: string): string {
    const translationKey = `audit-logs.field.${key}`;
    const translated = this._translate.instant(translationKey);
    if (translated !== translationKey) return translated;
    // Fallback: split camelCase into Title Case
    return key
      .replace(/([A-Z])/g, ' $1')
      .replace(/^./, (c) => c.toUpperCase())
      .trim();
  }

  protected isOldNew(value: unknown): value is { old: unknown; new: unknown } {
    return (
      typeof value === 'object' && value !== null && 'old' in value && 'new' in (value as object)
    );
  }

  protected formatValue(value: unknown, property: string): string {
    if (value === null || value === undefined) return '';
    if (typeof value === 'boolean') {
      return this._translate.instant(value ? 'common.yes' : 'common.no');
    }
    const str = String(value);
    if (property === 'failureCode') {
      const translationKey = `audit-logs.failureCode.${str}`;
      const translated = this._translate.instant(translationKey);
      if (translated !== translationKey) return translated;
    }
    if (/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}/.test(str)) {
      return this._localizedDate.transform(str, 'dd/MM/yyyy HH:mm:ss') ?? str;
    }
    return str;
  }
}

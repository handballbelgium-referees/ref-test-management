import { inject, Injectable } from '@angular/core';
import { catchError, defer, first, map, Observable, of, throwError } from 'rxjs';
import { GetPrivacyNoticeGQL, GetPrivacyNoticeQuery } from '../../../graphql/generated';

export type PrivacyNotice = NonNullable<GetPrivacyNoticeQuery['privacyNotice']>;

export function isNoticeLanguage(value: string): boolean {
  return value === 'en' || value === 'nl' || value === 'fr' || value === 'de';
}

export function isNoticeRevision(value: string): boolean {
  return typeof value === 'string' &&
    /^(?:[a-f0-9]{32}|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12})$/i.test(value) &&
    !/^[0-]+$/.test(value);
}

function sameEdition(left: string, right: string): boolean {
  return left.replaceAll('-', '').toLowerCase() === right.replaceAll('-', '').toLowerCase();
}

// Format 1 fixes the reading order, paragraph count and local links for every archived translation.
const layout = [
  ['controller', 2, true],
  ['data', 1, false],
  ['participantGroups', 3, false],
  ['purposes', 1, false],
  ['basis', 1, false],
  ['recipients', 1, false],
  ['retention', 1, false],
  ['rights', 1, false],
  ['dataExport', 1, true],
  ['consentWithdrawal', 1, true],
  ['cookies', 1, true],
] as const;

function text(value: unknown): boolean {
  return typeof value === 'string' && value.trim().length > 0 && value.length <= 8192 &&
    !/[\p{Cc}<>{}\\]/u.test(value);
}

function validDate(value: string): boolean {
  const date = new Date(value);
  return /^\d{4}-\d{2}-\d{2}$/.test(value) && Number.isFinite(date.getTime()) &&
    date.toISOString().slice(0, 10) === value;
}

function complete(notice: PrivacyNotice, language: string, revision?: string): boolean {
  const { currentRevision, superseded, document, noticeEffectiveDate, serverTimeUtc, refreshAtUtc } = notice;
  if (notice.format !== 1 || !isNoticeRevision(notice.revision) || !isNoticeRevision(currentRevision) ||
      superseded !== !sameEdition(notice.revision, currentRevision) ||
      !sameEdition(notice.revision, revision ?? currentRevision)) return false;

  if (!text(notice.noticeVersion) || !/^[a-z0-9][a-z0-9._-]{0,31}$/.test(notice.noticeVersion) ||
      ![1, 2, 3].includes(notice.retentionYears) ||
      ![notice.controllerName, notice.controllerAddress, notice.contactEmail].every(text) ||
      !/^[^\s@?#%&"]+@[^\s@?#%&"]+$/.test(notice.contactEmail) ||
      !validDate(noticeEffectiveDate) ||
      ![serverTimeUtc, refreshAtUtc].every(value => /(?:Z|\+00:00)$/.test(value)) ||
      !(Date.parse(refreshAtUtc) > Date.parse(serverTimeUtc))) return false;

  if (document?.language !== language ||
      ![document.title, document.updated, document.consent, document.linkLabel].every(text) ||
      !Array.isArray(document.sections) || document.sections.length !== layout.length) return false;

  return layout.every(([key, count, linked], index) => {
    const section = document.sections[index];
    return section?.key === key && text(section.title) &&
      Array.isArray(section.paragraphs) && section.paragraphs.length === count && section.paragraphs.every(text) &&
      (linked ? text(section.linkLabel) : section.linkLabel === null);
  });
}

/** Every subscription checks the requested edition independently, including simultaneous offers. */
@Injectable({ providedIn: 'root' })
export class PrivacyNoticeData {
  private readonly query = inject(GetPrivacyNoticeGQL);

  read(language: string, revision?: string): Observable<PrivacyNotice | null> {
    if (!isNoticeLanguage(language) || (revision !== undefined && !isNoticeRevision(revision))) return of(null);

    return defer(() => this.query.fetch({
      variables: { language, revision },
      fetchPolicy: 'no-cache',
      errorPolicy: 'none',
      context: {
        queryDeduplication: false,
        headers: { 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' },
      },
    })).pipe(
      first(result => !('loading' in result && result.loading)),
      map(result => {
        if (result.error) throw result.error;
        const notice = result.data?.privacyNotice;
        return notice && complete(notice, language, revision) ? notice : null;
      }),
      // The page distinguishes a failed request from an unavailable edition, without exposing raw diagnostics.
      catchError(() => throwError(() => new Error('Privacy notice request failed.'))),
    );
  }
}

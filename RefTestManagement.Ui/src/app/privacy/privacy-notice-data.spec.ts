import { TestBed } from '@angular/core/testing';
import { firstValueFrom, Observable, of, throwError } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { GetPrivacyNoticeGQL, GetPrivacyNoticeQuery } from '../../../graphql/generated';
import { isNoticeLanguage, isNoticeRevision, PrivacyNotice, PrivacyNoticeData } from './privacy-notice-data';

const current = '12345678-9abc-4def-8123-456789abcdef';
const previous = '98765432-1abc-4def-8123-456789abcdef';

function notice(language = 'en', revision = current): PrivacyNotice {
  const section = (key: string, paragraphs: string[], linkLabel: string | null = null) =>
    ({ key, title: key, paragraphs, linkLabel });
  return {
    controllerName: 'Test controller',
    controllerAddress: 'Test address',
    contactEmail: 'notice@example.invalid',
    noticeVersion: 'v1.0',
    noticeEffectiveDate: '2031-02-01',
    retentionYears: 2,
    revision,
    currentRevision: current,
    superseded: revision !== current,
    format: 1,
    serverTimeUtc: '2031-02-02T12:00:00Z',
    refreshAtUtc: '2031-02-02T23:00:00Z',
    document: {
      language,
      consent: 'Confirmation',
      title: 'Privacy notice',
      linkLabel: 'Privacy',
      updated: 'Effective 01/02/2031, v1.0',
      sections: [
        section('controller', ['Assistance', 'Test controller, Test address, notice@example.invalid'], 'Contact'),
        section('data', ['Exam records']),
        section('participantGroups', ['Purpose', 'Lifetime', 'Corrections']),
        section('purposes', ['Purposes']),
        section('basis', ['Basis']),
        section('recipients', ['Recipients']),
        section('retention', ['2 years']),
        section('rights', ['Contact notice@example.invalid']),
        section('dataExport', ['Copy'], 'Request a copy'),
        section('consentWithdrawal', ['Withdrawal'], 'Request withdrawal'),
        section('cookies', ['Cookies'], 'Cookies'),
      ],
    },
  };
}

type Result = { loading?: boolean; data?: GetPrivacyNoticeQuery; error?: Error };

describe('PrivacyNoticeData', () => {
  const fetch = vi.fn<(options: unknown) => Observable<Result>>();
  let reader: PrivacyNoticeData;

  beforeEach(() => {
    fetch.mockReset();
    TestBed.configureTestingModule({ providers: [{ provide: GetPrivacyNoticeGQL, useValue: { fetch } }] });
    reader = TestBed.inject(PrivacyNoticeData);
  });

  it.each(['en', 'fr', 'nl', 'de'])('loads a fresh %s offer on each subscription', async language => {
    const edition = notice(language);
    fetch.mockReturnValue(of({ loading: true }, { data: { privacyNotice: edition } }));
    const read = reader.read(language);
    expect(await Promise.all([firstValueFrom(read), firstValueFrom(read)])).toEqual([edition, edition]);
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(fetch).toHaveBeenCalledWith({
      variables: { language, revision: undefined },
      fetchPolicy: 'no-cache',
      errorPolicy: 'none',
      context: {
        queryDeduplication: false,
        headers: { 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' },
      },
    });
  });

  it('only accepts an older edition when explicitly requested in the correct language', async () => {
    const edition = notice('fr', previous);
    fetch.mockReturnValue(of({ data: { privacyNotice: edition } }));
    const compact = previous.replaceAll('-', '').toUpperCase();
    expect(await firstValueFrom(reader.read('fr', compact))).toEqual(edition);
    expect(fetch).toHaveBeenLastCalledWith(expect.objectContaining({ variables: { language: 'fr', revision: compact } }));
    expect(await firstValueFrom(reader.read('fr'))).toBeNull();
    expect(await firstValueFrom(reader.read('fr', current))).toBeNull();
    expect(await firstValueFrom(reader.read('de', previous))).toBeNull();
  });

  it('never sends invalid references or uses a language fallback', async () => {
    for (const language of ['', 'en-GB', 'FR', 'de ']) {
      expect(isNoticeLanguage(language)).toBe(false);
      expect(await firstValueFrom(reader.read(language))).toBeNull();
    }
    for (const revision of ['', 'v1', '0'.repeat(32), current + '?extra', current.replace('-', '')]) {
      expect(isNoticeRevision(revision)).toBe(false);
      expect(await firstValueFrom(reader.read('en', revision))).toBeNull();
    }
    expect(fetch).not.toHaveBeenCalled();
  });

  const invalid: [string, (edition: PrivacyNotice) => void][] = [
    ['new format', edition => edition.format++],
    ['inconsistent current edition', edition => edition.superseded = true],
    ['invalid revision', edition => edition.revision = 'unknown'],
    ['invalid current revision', edition => edition.currentRevision = 'unknown'],
    ['missing version', edition => edition.noticeVersion = ''],
    ['impossible date', edition => edition.noticeEffectiveDate = '2031-02-29'],
    ['invalid refresh', edition => edition.refreshAtUtc = edition.serverTimeUtc],
    ['missing contact', edition => edition.contactEmail = ''],
    ['empty confirmation', edition => edition.document.consent = ' '],
    ['markup', edition => edition.document.title = '<b>Title</b>'],
    ['missing section', edition => edition.document.sections.pop()],
    ['incorrect order', edition => edition.document.sections.reverse()],
    ['missing paragraph', edition => edition.document.sections[2].paragraphs.pop()],
    ['blank paragraph', edition => edition.document.sections[0].paragraphs[1] = ''],
    ['missing link', edition => edition.document.sections[0].linkLabel = null],
    ['unexpected link', edition => edition.document.sections[1].linkLabel = 'Extra'],
  ];

  it.each(invalid)('withholds the entire document for %s', async (_reason, change) => {
    const edition = notice();
    change(edition);
    fetch.mockReturnValue(of({ data: { privacyNotice: edition } }));
    expect(await firstValueFrom(reader.read('en'))).toBeNull();
  });

  it('keeps a missing publication distinct from failed reads and discards diagnostics and partial results', async () => {
    const error = new Error('test diagnostic');
    fetch.mockReturnValueOnce(of({ data: { privacyNotice: null } }))
      .mockReturnValueOnce(throwError(() => error))
      .mockReturnValueOnce(of({ data: { privacyNotice: notice() }, error }));
    expect(await firstValueFrom(reader.read('en'))).toBeNull();
    await expect(firstValueFrom(reader.read('en'))).rejects.toThrow(/^Privacy notice request failed\.$/);
    await expect(firstValueFrom(reader.read('en'))).rejects.toThrow(/^Privacy notice request failed\.$/);
    expect(fetch).toHaveBeenCalledTimes(3);
  });
});

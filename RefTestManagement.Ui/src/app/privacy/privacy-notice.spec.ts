import { registerLocaleData } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, Observable, of, Subject, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import de from '../../../public/i18n/de.json';
import en from '../../../public/i18n/en.json';
import fr from '../../../public/i18n/fr.json';
import nl from '../../../public/i18n/nl.json';
import { PrivacyNotice } from './privacy-notice';
import { PrivacyNotice as Edition, PrivacyNoticeData } from './privacy-notice-data';

describe('PrivacyNotice', () => {
  const locales = { en, nl, fr, de };
  type Language = keyof typeof locales;
  const current = '12345678-9abc-4def-8123-456789abcdef';
  const archived = '98765432-1abc-4def-8123-456789abcdef';
  const notice = {
    controllerName: 'Handball Belgium',
    controllerAddress: 'Arena 1, 1000 Brussels, Belgium',
    contactEmail: 'privacy@example.com',
    noticeVersion: 'v2.3',
    noticeEffectiveDate: '2026-09-22',
    retentionYears: 3,
  };
  const read = vi.fn<(language: Language, revision?: string) => Observable<Edition | null>>();

  // The reader returns already rendered copy, even when the translation service has different words.
  function edition(provider: 'Auth0' | 'Keycloak', language: Language, revision = current): Edition {
    const locale = locales[language];
    const copy = locale.privacy;
    const groups = copy.participantGroups;
    const section = (key: string, title: string, paragraphs: string[], linkLabel: string | null = null) =>
      ({ key, title, paragraphs, linkLabel });
    const controller = copy.controller.body
      .replace('{{controllerName}}', notice.controllerName)
      .replace('{{controllerAddress}}', notice.controllerAddress)
      .replace('{{contactEmail}}', notice.contactEmail);
    return {
      ...notice,
      revision,
      currentRevision: current,
      superseded: revision !== current,
      format: 1,
      serverTimeUtc: '2026-10-12T12:00:00Z',
      refreshAtUtc: '2026-10-12T22:00:00Z',
      document: {
        language,
        consent: locale.ref_test.privacy_consent,
        linkLabel: locale.ref_test.privacy_consent_link,
        title: revision === current ? copy.title : 'Archived ' + language,
        updated: copy.updated.replace('{{effectiveDate}}', '22/09/2026').replace('{{noticeVersion}}', notice.noticeVersion),
        sections: [
          section('controller', copy.controller.title, [copy.assistance.guidance, controller], copy.assistance.contact),
          section('data', copy.data.title, [copy.data.body]),
          section('participantGroups', groups.title, [groups.purpose, groups.retention, groups.corrections]),
          section('purposes', copy.purposes.title, [copy.purposes.body]),
          section('basis', copy.basis.title, [copy.basis.body]),
          section('recipients', copy.recipients.title, [
            copy.recipients.body.replace('{{identityProvider}}', provider),
          ]),
          section('retention', copy.retention.title, [copy.retention.body.replace('{{retentionYears}}', '3')]),
          section('rights', copy.rights.title, [copy.rights.body.replace('{{contactEmail}}', notice.contactEmail)]),
          section('dataExport', copy.dataExport.title, [copy.dataExport.description], copy.dataExport.requestLink),
          section('consentWithdrawal', copy.consentWithdrawal.title,
            [copy.consentWithdrawal.description], copy.consentWithdrawal.requestLink),
          section('cookies', locale.cookies.title, [locale.cookies.intro], locale.footer.cookies),
        ],
      },
    };
  }

  beforeEach(async () => {
    const frenchLocale = await import('@angular/common/locales/fr');
    const dutchLocale = await import('@angular/common/locales/nl');
    const germanLocale = await import('@angular/common/locales/de');
    registerLocaleData(frenchLocale.default, 'fr-BE');
    registerLocaleData(dutchLocale.default, 'nl-BE');
    registerLocaleData(germanLocale.default, 'de-BE');

    read.mockReset().mockImplementation((language, revision) => of(edition('Keycloak', language, revision)));
    TestBed.configureTestingModule({
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        provideRouter([{ path: 'privacy', component: PrivacyNotice }]),
        { provide: PrivacyNoticeData, useValue: { read } },
      ],
    });

    const translate = TestBed.inject(TranslateService);
    for (const [language, locale] of Object.entries(locales)) translate.setTranslation(language, locale, true);
    await firstValueFrom(translate.use('en'));
  });

  afterEach(() => {
    TestBed.resetTestingModule();
  });

  async function renderPrivacyNotice(url = '/privacy') {
    const harness = await RouterTestingHarness.create(url);
    const settle = () => harness.fixture.whenStable();
    await settle();
    const root = harness.fixture.nativeElement as HTMLElement;
    return { harness, root, settle };
  }

  it.each([
    ['en', en],
    ['nl', nl],
    ['fr', fr],
    ['de', de],
  ] as const)('explains group retention and staff verification in %s', async (language, locale) => {
    const translate = TestBed.inject(TranslateService);
    await firstValueFrom(translate.use(language));
    const { root } = await renderPrivacyNotice('/privacy#privacy-assistance');
    expect(root.querySelector('article')?.lang).toBe(language);
    expect(root.querySelector('h1')?.textContent).toContain(locale.privacy.title);
    expect(locale.privacy.recipients.body.match(/\{\{identityProvider\}\}/g)).toHaveLength(1);
    expect(locale.privacy.recipients.body).not.toMatch(/Auth0|Keycloak/i);
    expect(root.textContent).toContain(locale.privacy.recipients.body.replace('{{identityProvider}}', 'Keycloak'));
    expect(root.textContent).not.toContain('{{identityProvider}}');
    const assistance = root.querySelector('#privacy-assistance');
    expect(document.activeElement).toBe(assistance);
    expect(assistance?.textContent).toContain(locale.privacy.assistance.guidance);
    expect(assistance?.querySelector('a')?.getAttribute('href')).toBe('mailto:' + notice.contactEmail);
    const groups = root.querySelector('[aria-labelledby="privacy-groups-title"]');
    expect(groups?.textContent).toContain(locale.privacy.participantGroups.purpose);
    expect(groups?.textContent).toContain(locale.privacy.participantGroups.retention);
    expect(groups?.textContent).toContain(locale.privacy.participantGroups.corrections);
    expect(groups?.textContent).toContain('12');
  });

  it.each([
    ['Auth0', current],
    ['Keycloak', current],
    ['Auth0', archived],
    ['Keycloak', archived],
  ] as const)('preserves the published %s disclosure for revision %s', async (provider, revision) => {
    read.mockImplementation((language, requested) => of(edition(provider, language, requested)));
    const { root, settle } = await renderPrivacyNotice('/privacy?revision=' + revision + '&lang=fr');
    const recipients = () => root.querySelector('[aria-labelledby="privacy-recipients-title"] p')?.textContent;

    expect(recipients()).toBe(fr.privacy.recipients.body.replace('{{identityProvider}}', provider));
    const select = root.querySelector<HTMLSelectElement>('#notice-language')!;
    select.value = 'nl';
    select.dispatchEvent(new Event('change'));
    await settle();

    expect(read).toHaveBeenLastCalledWith('nl', revision);
    expect(recipients()).toBe(nl.privacy.recipients.body.replace('{{identityProvider}}', provider));
  });

  it('uses the French article in the consent link and keeps the standalone footer label', async () => {
    const { root } = await renderPrivacyNotice('/privacy?lang=fr');

    expect(root.querySelector('article')?.textContent).toContain('J’ai lu et j’accepte l’avis de confidentialité');
    expect(fr.ref_test.privacy_consent_link).toBe('l’avis de confidentialité');
    expect(fr.footer.privacy).toBe('Avis de confidentialité');
  });

  it('renders the backend privacy notice metadata instead of hard-coded copy', async () => {
    const { root } = await renderPrivacyNotice();
    const retentionCopy = en.privacy.retention.body.replace('{{retentionYears}}', '3');

    const text = root.textContent.replace(/\s+/g, ' ').trim();

    expect(text).toMatch(/Effective from .*2026.*\(version v2\.3\)\./);
    expect(text).toContain(
      en.privacy.controller.body
        .replace('{{controllerName}}', notice.controllerName)
        .replace('{{controllerAddress}}', notice.controllerAddress)
        .replace('{{contactEmail}}', notice.contactEmail),
    );
    expect(retentionCopy).toContain(
      'after creation for pending-approval or rejected records.',
    );
    expect(text).toContain(retentionCopy);
    expect(text).toContain(
      en.privacy.rights.body.replace('{{contactEmail}}', notice.contactEmail),
    );
  });

  it('explains that withdrawal redacts identifiers without permanently deleting the RefTest', async () => {
    const { root } = await renderPrivacyNotice();
    const text = root.textContent.replace(/\s+/g, ' ').trim();
    const withdrawalCopy = en.privacy.consentWithdrawal.description;

    expect(text).toContain(withdrawalCopy);
    expect(text).toContain('we delete matching group contacts');
    expect(withdrawalCopy).toContain('leave all matching groups');
    expect(withdrawalCopy).toContain('background processing redacts identifying details');
    expect(withdrawalCopy).toContain('A redacted RefTest record and audit trail may remain');
    expect(withdrawalCopy).toContain('removing it entirely is a separate step');
  });

  it('links to a separate export request page without rendering the request form or confirmation card', async () => {
    const { root } = await renderPrivacyNotice('/privacy?lang=en&extra=discard');
    const requestLink = root.querySelector('a[href="/privacy/export-request?lang=en"]');
    if (!requestLink) throw new Error('The personal data export request link was not rendered.');

    const title = root.querySelector('#privacy-data-export-title');
    expect(title?.querySelector('a')).toBeNull();
    expect(title?.textContent).toContain('Request a copy of your personal data');
    expect(requestLink.textContent).toContain('Open the request form');
    expect(requestLink.closest('p')).not.toBeNull();
    expect(root.querySelector('form')).toBeNull();
    expect(root.querySelector('#privacy-data-export-email')).toBeNull();
    expect(root.querySelector('#privacy-data-export-confirmation-title')).toBeNull();
  });

  it('links to a public withdrawal request form and preserves the selected locale', async () => {
    const { root } = await renderPrivacyNotice('/privacy?lang=en&extra=discard');
    const withdrawalLink = root.querySelector('a[href="/privacy/withdrawal-request?lang=en"]');

    if (!withdrawalLink) throw new Error('The consent withdrawal request link was not rendered.');

    expect(withdrawalLink.textContent).toContain('Open the withdrawal request form');
    expect(root.querySelector('form')).toBeNull();
  });

  it('links to the cookie policy page from the privacy notice', async () => {
    const { root } = await renderPrivacyNotice('/privacy?lang=en#cookies');
    const section = root.querySelector('#cookies');

    if (!section) throw new Error('The cookie policy summary was not rendered.');

    expect(document.activeElement).toBe(section);
    const link = section.querySelector('a[href="/cookies?lang=en"]');
    expect(link).not.toBeNull();
    expect(section.textContent.replace(/\s+/g, ' ')).toContain(en.cookies.intro);
  });

  it('shows the pinned words despite cached translations and limits navigation to the reading language', async () => {
    const pinned = edition('Auth0', 'fr', archived);
    pinned.document.sections[1].paragraphs = ['Archived paragraph'];
    read.mockReturnValue(of(pinned));
    const { root, settle } = await renderPrivacyNotice('/privacy?revision=' + archived + '&lang=fr&extra=discard');
    const translate = TestBed.inject(TranslateService);
    await firstValueFrom(translate.use('de'));
    await settle();

    expect(read).toHaveBeenLastCalledWith('fr', archived);
    expect(root.querySelector('article')?.lang).toBe('fr');
    expect(root.querySelector('h1')?.lang).toBe('fr');
    expect(root.querySelector('article h2[lang="de"]')?.textContent).toContain(de.privacy.edition.confirmation);
    expect(root.querySelector('a[href^="mailto:"]')).toBeNull();
    expect(root.querySelector('#privacy-assistance a')?.getAttribute('href')).toBe('/privacy?lang=fr#privacy-assistance');
    expect(root.querySelector('h1')?.textContent).toContain(pinned.document.title);
    expect(root.querySelector('app-banner')?.textContent).toContain(de.privacy.edition.superseded);
    expect(root.textContent).toContain('Archived paragraph');
    expect(root.textContent).toContain(fr.privacy.recipients.body.replace('{{identityProvider}}', 'Auth0'));
    expect(root.textContent).not.toContain('Keycloak');
    expect(root.textContent).not.toContain(fr.privacy.data.body);
    expect(root.textContent).not.toContain(de.privacy.data.body);
    expect(root.querySelector('#notice-current')?.getAttribute('href')).toBe('/privacy?lang=fr');
    expect(root.querySelector('#notice-assistance')?.getAttribute('href')).toBe('/privacy?lang=fr#privacy-assistance');
    for (const path of ['/privacy/export-request', '/privacy/withdrawal-request', '/cookies']) {
      expect(root.querySelector('a[href="' + path + '?lang=fr"]')).not.toBeNull();
    }
    for (const link of root.querySelectorAll('a[href]')) {
      expect(link.getAttribute('href')).not.toMatch(/discard|revision=/);
    }
  });

  it('changes only the reading language and returns to the original archived translation', async () => {
    const { root, settle } = await renderPrivacyNotice('/privacy?revision=' + archived + '&lang=fr#cookies');
    const select = root.querySelector<HTMLSelectElement>('#notice-language')!;
    expect(select.value).toBe('fr');
    select.focus();
    select.value = 'nl';
    select.dispatchEvent(new Event('change'));
    await settle();
    expect(read).toHaveBeenLastCalledWith('nl', archived);
    expect(root.querySelector('article')?.lang).toBe('nl');
    expect(root.querySelector('h1')?.textContent).toContain('Archived nl');
    expect(root.textContent).toContain(en.privacy.edition.translation);
    expect(document.activeElement).toBe(select);
    expect(TestBed.inject(TranslateService).currentLang()).toBe('en');

    root.querySelector<HTMLButtonElement>('#notice-original')!.click();
    await settle();
    expect(read).toHaveBeenLastCalledWith('fr', archived);
    expect(root.querySelector('article')?.lang).toBe('fr');
    expect(root.querySelector('h1')?.textContent).toContain('Archived fr');
    expect(document.activeElement).toBe(select);
    expect(TestBed.inject(TranslateService).currentLang()).toBe('en');
  });

  it.each([
    'revision=invalid&lang=en',
    'revision=' + archived,
    'revision=' + archived + '&revision=' + current + '&lang=en',
    'revision=' + archived + '&lang=en&lang=nl',
    'lang=invalid',
  ])('does not request or silently substitute an invalid link (%s)', async query => {
    const { root } = await renderPrivacyNotice('/privacy?' + query);
    expect(read).not.toHaveBeenCalled();
    expect(root.querySelector('[role="status"]')).not.toBeNull();
    expect(root.querySelector('#notice-current')?.getAttribute('href')).toBe('/privacy?lang=en');
    expect(root.textContent).not.toContain(en.privacy.data.body);
    expect(root.textContent).not.toContain('invalid');
  });

  it('does not fall back to the current edition for an unknown revision', async () => {
    read.mockReturnValueOnce(of(null));
    const { root } = await renderPrivacyNotice('/privacy?revision=' + archived + '&lang=de');
    expect(read).toHaveBeenCalledExactlyOnceWith('de', archived);
    expect(root.querySelector('#notice-current')?.getAttribute('href')).toBe('/privacy?lang=de');
    expect(root.textContent).not.toContain(de.privacy.data.body);
    expect(root.querySelector('a[href^="mailto:"]')).toBeNull();
  });

  it('ignores a late response from an earlier navigation and clears the previous copy while loading', async () => {
    const delayed = new Subject<Edition>();
    const { harness, root, settle } = await renderPrivacyNotice('/privacy?revision=' + archived + '&lang=nl');
    expect(root.textContent).toContain('Archived nl');
    read.mockReturnValueOnce(delayed);
    await harness.navigateByUrl('/privacy?revision=' + archived + '&lang=fr', PrivacyNotice);
    await settle();
    expect(root.textContent).toContain(en.privacy.loading);
    expect(root.textContent).not.toContain('Archived nl');
    await harness.navigateByUrl('/privacy?lang=de', PrivacyNotice);
    delayed.next(edition('Auth0', 'fr', archived));
    delayed.complete();
    await settle();
    expect(root.querySelector('article')?.lang).toBe('de');
    expect(root.querySelector('h1')?.textContent).toContain(de.privacy.title);
    expect(root.textContent).not.toContain('Archived fr');
    expect(root.querySelector('#notice-current')).toBeNull();
  });

  it('shows a successful missing-notice state instead of the loading state', async () => {
    read.mockReturnValueOnce(of(null));
    const { root } = await renderPrivacyNotice();
    expect(root.textContent).toContain(en.privacy.empty);
    expect(root.querySelector('[role="alert"]')).toBeNull();
    expect(root.textContent).toContain(en.privacy.assistance.unavailable);
    expect(root.querySelector('a[href^="mailto:"]')).toBeNull();
    expect(root.textContent).not.toContain(en.privacy.loading);
  });

  it('shows query failures separately and retries them', async () => {
    read.mockReturnValueOnce(throwError(() => new Error('test diagnostic')));
    const { root, settle } = await renderPrivacyNotice('/privacy?lang=en#privacy-assistance');
    expect(root.querySelector('app-banner')?.textContent).toContain('Could not load the privacy notice.');
    expect(root.textContent).not.toContain('test diagnostic');
    expect(root.textContent).not.toContain(en.privacy.empty);
    expect(root.textContent).toContain(en.privacy.assistance.unavailable);
    expect(root.querySelector('a[href="/privacy/export-request?lang=en"]')).not.toBeNull();
    expect(root.querySelector('a[href="/privacy/withdrawal-request?lang=en"]')).not.toBeNull();

    expect(read).toHaveBeenCalledOnce();
    root.querySelector<HTMLButtonElement>('#notice-retry')!.click();
    await settle();
    expect(read).toHaveBeenCalledTimes(2);
    expect(document.activeElement).toBe(root.querySelector('#privacy-assistance'));
    expect(root.textContent).toContain(
      en.privacy.controller.body
        .replace('{{controllerName}}', notice.controllerName)
        .replace('{{controllerAddress}}', notice.controllerAddress)
        .replace('{{contactEmail}}', notice.contactEmail),
    );
  });
});

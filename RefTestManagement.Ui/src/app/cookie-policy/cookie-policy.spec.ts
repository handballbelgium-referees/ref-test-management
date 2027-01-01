import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { firstValueFrom, of } from 'rxjs';
import { beforeEach, describe, expect, it } from 'vitest';
import de from '../../../public/i18n/de.json';
import en from '../../../public/i18n/en.json';
import fr from '../../../public/i18n/fr.json';
import nl from '../../../public/i18n/nl.json';
import { CookiePolicy } from './cookie-policy';
import { IdentityProviderConfig } from './identity-provider-config';

describe('CookiePolicy', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideTranslateService({ fallbackLang: 'en' }),
        provideRouter([]),
        { provide: IdentityProviderConfig, useValue: { getProviderName: () => of('Keycloak') } },
      ],
    });
  });

  it.each([
    ['en', en.cookies], ['nl', nl.cookies], ['fr', fr.cookies], ['de', de.cookies],
  ] as const)('renders every cookie section and the staff session safeguard in %s', async (language, cookies) => {
    const translate = TestBed.inject(TranslateService);
    translate.setTranslation(language, { cookies });
    await firstValueFrom(translate.use(language));
    const fixture = TestBed.createComponent(CookiePolicy);
    await fixture.whenStable();
    const text = (fixture.nativeElement as HTMLElement).textContent.replace(/\s+/g, ' ');

    expect(text).toContain(cookies.title);
    expect(text).toContain(cookies.intro);
    expect(text).toContain(cookies.authTitle);
    expect(text).toContain(cookies.authBody);
    expect(text).toContain(cookies.staffBindingBody);
    expect(cookies.staffBindingBody).toContain('__Host-RTM-StaffBinding');
    expect(text).toContain(cookies.loginBody);
    expect(text).toContain(cookies.storageBody);
    expect(text).toContain(cookies.thirdPartyBody.replaceAll('{{ provider }}', 'Keycloak'));
  });
});

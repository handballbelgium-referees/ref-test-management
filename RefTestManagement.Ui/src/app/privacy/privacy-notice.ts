import {
  afterRenderEffect, Component, computed, DOCUMENT, effect, inject, linkedSignal, signal, untracked,
} from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { catchError, map, of, startWith, switchMap, timer } from 'rxjs';
import { IsolatedBannerManager } from '../services/banner';
import { Banner } from '../shared/components/banner/banner';
import {
  isNoticeLanguage, isNoticeRevision, PrivacyNotice as PublishedNotice, PrivacyNoticeData,
} from './privacy-notice-data';

type Page = { state: 'loading' | 'invalid' | 'missing' | 'error' | 'ready'; notice: PublishedNotice | null };
const loading: Page = { state: 'loading', notice: null };

@Component({
  selector: 'app-privacy-notice',
  imports: [RouterLink, TranslatePipe, Banner],
  templateUrl: './privacy-notice.html',
  host: { class: 'block' },
})
export class PrivacyNotice {
  private readonly route = inject(ActivatedRoute);
  private readonly translate = inject(TranslateService);
  private readonly data = inject(PrivacyNoticeData);
  private readonly document = inject(DOCUMENT);
  private readonly params = toSignal(this.route.queryParamMap, { initialValue: this.route.snapshot.queryParamMap });
  private readonly fragment = toSignal(this.route.fragment, { initialValue: this.document.location.hash.slice(1) });
  private readonly retries = signal(0);

  protected readonly banner = new IsolatedBannerManager();
  protected readonly uiLanguage = this.translate.currentLang;
  protected readonly original = computed(() => {
    const params = this.params();
    const revision = params.get('revision');
    const language = params.get('lang');
    if (params.getAll('lang').length > 1 || params.getAll('revision').length > 1 ||
        (language !== null && !isNoticeLanguage(language)) ||
        (revision !== null && (!language || !isNoticeRevision(revision)))) return null;
    const preferred = language ?? this.translate.currentLang() ?? 'en';
    return { language: isNoticeLanguage(preferred) ? preferred : 'en', revision: revision ?? undefined };
  });

  // Only an explicit choice on this page changes the reading language of a pinned link.
  protected readonly reading = linkedSignal(() => this.original());
  protected readonly language = computed(() => this.reading()?.language ?? this.original()?.language ?? 'en');
  protected readonly translated = computed(() => this.language() !== this.original()?.language && !!this.original());
  private readonly request = computed(() => ({ choice: this.reading(), retry: this.retries() }));

  private readonly result = toSignal(toObservable(this.request).pipe(
    switchMap(request => {
      const read = request.choice ? this.data.read(request.choice.language, request.choice.revision).pipe(
        map((notice): Page => ({ notice, state: notice ? 'ready' : 'missing' })),
        catchError(() => of<Page>({ state: 'error', notice: null })),
      ) : of<Page>({ state: 'invalid', notice: null });
      return read.pipe(startWith(loading), map(page => ({ page, request })));
    }),
  ));

  // Hide old copy synchronously, including the render before toObservable emits a route change.
  protected readonly page = computed(() => {
    const result = this.result();
    return result?.request === this.request() ? result.page : loading;
  });
  readonly privacyNotice = computed(() => this.page().notice);

  constructor() {
    effect(() => {
      this.translate.currentLang();
      const page = this.page();
      // The manager reads its list to prevent duplicates. Only the edition and UI language
      // should cause a new announcement, never dismissal of the previous banner.
      untracked(() => {
        this.banner.clear();
        if (page.state === 'error') this.banner.error(this.translate.instant('privacy.error'), '', 0);
        else if (page.notice?.superseded)
          this.banner.status(this.translate.instant('privacy.edition.superseded'), true);
      });
    });

    effect(onCleanup => {
      const notice = this.privacyNotice();
      if (!notice) return;
      const delay = Date.parse(notice.refreshAtUtc) - Date.parse(notice.serverTimeUtc);
      const refresh = timer(Math.max(1000, delay)).subscribe(() => this.retry());
      onCleanup(() => refresh.unsubscribe());
    });

    // The target may be absent until the requested edition arrives. Never treat a URL
    // fragment as a selector, or move focus away from the language picker on a switch.
    afterRenderEffect(() => {
      const target = this.fragment() || this.document.location.hash.slice(1);
      if (this.page().state === 'loading' || this.document.activeElement?.id === 'notice-language') return;
      if (target === 'privacy-assistance' || target === 'cookies') this.document.getElementById(target)?.focus();
    });
  }

  protected retry(): void {
    this.retries.update(n => n + 1);
  }

  protected readLanguage(language: string): void {
    const revision = this.privacyNotice()?.revision ?? this.reading()?.revision;
    if (revision && isNoticeLanguage(language)) this.reading.set({ language, revision });
  }

  protected heading(key: string): string {
    switch (key) {
      case 'controller': return 'privacy-assistance-title';
      case 'participantGroups': return 'privacy-groups-title';
      case 'dataExport': return 'privacy-data-export-title';
      case 'consentWithdrawal': return 'privacy-withdrawal-title';
      default: return 'privacy-' + key + '-title';
    }
  }
}

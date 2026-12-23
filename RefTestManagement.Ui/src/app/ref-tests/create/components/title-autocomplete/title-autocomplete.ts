import {
  Component,
  DestroyRef,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { TranslatePipe } from '@ngx-translate/core';
import { QueryRef } from 'apollo-angular';
import { catchError, map, Observable, of, Subject, switchMap, take, tap, timeout, timer } from 'rxjs';
import {
  ResolveTitleMatchGQL,
  GetRefTestTitlesGQL,
  GetRefTestTitlesQuery,
  GetRefTestTitlesQueryVariables,
} from '../../../../../../graphql/generated';
import { OrganizerSession } from '../../../../auth/services/organizer-session';
import { LocalizedDate } from '../../../../shared/pipes/localized-date';

interface ITitle {
  id: string;
  value: string;
}

interface ISearchResult {
  searchTerm: string;
  titles: ITitle[];
  isSearching: boolean;
  hasNextPage: boolean;
  endCursor?: string;
  error: boolean;
}

@Component({
  selector: 'app-title-autocomplete',
  imports: [TranslatePipe, LocalizedDate],
  templateUrl: './title-autocomplete.html',
  host: {
    class: 'host',
  },
})
export class TitleAutocomplete {
  private readonly _destroyRef = inject(DestroyRef);
  private readonly _getRefTestTitlesGQL = inject(GetRefTestTitlesGQL);

  private readonly matchQuery = inject(ResolveTitleMatchGQL);
  protected readonly ambiguous = signal(false);

  protected duplicateLabel(value: string): boolean {
    return this.suggestions().filter(row => row.value === value).length > 1;
  }

  readonly initialTitle = input<{ id?: string; name: string } | null>(null);
  readonly selectTitle = output<{ id?: string; name: string }>();

  matches(choice: { id?: string; name: string }): boolean {
    const selected = this.selectedTitle();
    return !!selected && selected.id === choice.id && selected.name === choice.name &&
      this.searchTerm().trim() === choice.name.trim();
  }

  private proposal?: { name: string };

  // The dialog owns the proposal across refreshes. Only an explicit, verified
  // new-name selection can originate it, never a restored value or copied text.
  isVerifiedProposal(choice: { id?: string; name: string }): boolean {
    return !choice.id && choice === this.proposal && this.selectedTitle() === choice && this.matches(choice);
  }

  protected readonly currentDate = new Date();

  protected readonly searchTerm = signal('');
  protected readonly suggestions = signal<ITitle[]>([]);
  private readonly _pendingBlur = signal(false);
  private blurTimer?: ReturnType<typeof setTimeout>;
  protected readonly _verifiedNoExactMatch = signal<string | null>(null);
  private _exactTitleLookupInProgress = false;
  private _exactTitleLookupId = 0;
  private _exactTitleLookupErrorTerm: string | null = null;
  protected readonly searching = signal(false);
  protected readonly searchError = signal(false);
  protected readonly searchSucceeded = signal(false);
  protected readonly showDropdown = signal(false);
  protected readonly highlightedIndex = signal(-1);
  private navigated = false;
  protected readonly selectedTitle = signal<{ id?: string; name: string } | null>(null);
  private readonly isFocused = signal(false);
  protected readonly hasNextPage = signal(false);
  protected readonly loadingMore = signal(false);
  protected readonly loadingMoreError = signal(false);
  private _endCursor = signal<string | undefined>(undefined);
  private _queryRef: QueryRef<GetRefTestTitlesQuery, GetRefTestTitlesQueryVariables> | null = null;

  private readonly _searchSubject = new Subject<{ term: string; fresh: boolean } | null>();
  private paused = false;
  private pendingSearch = false;
  // Retain freshness through debounce, refocus and errors until a complete first page arrives.
  private freshTerm: string | null = null;
  private resumeExact = false;
  private commitAfterLookup = false;
  // Only explicit Enter survives a failed check or an interrupted page. Editing,
  // dismissal and selection cancel it even if the same spelling returns.
  private pendingEntry: string | null = null;

  private readonly _searchResult = toSignal(
    this._searchSubject.pipe(
      // A cancellation must bypass debounce and detach the old watch immediately.
      switchMap(request => request ? timer(300).pipe(map(() => request)) : of(null)),
      switchMap((request): Observable<ISearchResult | null> => {
        if (!request) return of(null);
        const trimmedTerm = request.term;
        const where = trimmedTerm.length > 0 ? { value: { contains: trimmedTerm } } : undefined;
        this.searching.set(true);
        this.searchError.set(false);
        this.searchSucceeded.set(false);

        this._queryRef = this._getRefTestTitlesGQL.watch({
          variables: {
            first: 10,
            where,
            order: { value: 'ASC' },
          },
          fetchPolicy: request.fresh ? 'network-only' : 'cache-first',
          context: request.fresh ? { queryDeduplication: false } : undefined,
        });

        return this._queryRef.valueChanges.pipe(
          map((result): ISearchResult => {
            const edges = result.data?.refTestTitles?.edges ?? [];
            const pageInfo = result.data?.refTestTitles?.pageInfo;
            return {
              searchTerm: trimmedTerm,
              titles: edges
                .filter((edge) => !!edge?.node)
                .map((edge) => ({
                  id: edge!.node!.id!,
                  value: edge!.node!.value!,
                })),
              isSearching: result.loading,
              hasNextPage: pageInfo?.hasNextPage ?? false,
              endCursor: pageInfo?.endCursor ?? undefined,
              error: !!result.error || (!result.loading && (
                !Array.isArray(result.data?.refTestTitles?.edges) ||
                (request.fresh && (typeof pageInfo?.hasNextPage !== 'boolean' ||
                  (pageInfo.hasNextPage && !pageInfo.endCursor))) ||
                edges.some(edge => !edge?.node?.id || !edge.node.value)
              )),
            };
          }),
          catchError(() =>
            of<ISearchResult>({
              searchTerm: trimmedTerm,
              titles: [],
              isSearching: false,
              hasNextPage: false,
              error: true,
            }),
          ),
        );
      }),
      tap(result => {
        if (result && result.searchTerm === this.searchTerm().trim() && !result.isSearching) {
          this.pendingSearch = false;
        }
      }),
    ),
    { initialValue: null },
  );

  private search(fresh = false): void {
    this.cancelSearch(fresh);
    const term = this.searchTerm().trim();
    if (fresh) this.freshTerm = term;
    this.pendingSearch = true;
    if (!this.paused) this._searchSubject.next({ term, fresh });
  }

  private cancelSearch(preserveEntry = false): void {
    if (!preserveEntry) this.pendingEntry = null;
    this.freshTerm = null;
    this.pendingSearch = false;
    this.resumeExact = false;
    this.detachWatch();
  }

  private detachWatch(): void {
    this._searchSubject.next(null);
    this._queryRef = null;
    this.loadingMore.set(false);
  }

  private suspendSearch(paused: boolean): void {
    if (paused === this.paused) return;
    this.paused = paused;
    if (paused) {
      this.resumeExact = this._exactTitleLookupInProgress;
      this.cancelExactTitleLookup();
      // Rebuild an interrupted page from the start instead of appending to stale rows.
      this.pendingSearch ||= this.loadingMore();
      if (this.resumeExact || this.pendingSearch) this.detachWatch();
      if (this.pendingSearch) {
        // An interrupted cursor must be discarded before restarting either lookup.
        if (this.resumeExact) {
          if (this.commitAfterLookup) this.pendingEntry = this.searchTerm().trim();
          this._pendingBlur.set(!this.commitAfterLookup);
        }
        this.resumeExact = false;
        this.suggestions.set([]);
        this.highlightedIndex.set(-1);
        this.hasNextPage.set(false);
        this._endCursor.set(undefined);
        this.loadingMoreError.set(false);
        this.searchSucceeded.set(false);
        this.searching.set(true);
      }
      return;
    }

    const term = this.searchTerm().trim();
    if (!term || this.selectedTitle()) {
      if (this.pendingSearch || this.resumeExact) {
        this.cancelSearch();
        this.searching.set(false);
      }
    } else if (this.resumeExact) {
      this.resumeExact = false;
      this.verifyExactTitleDoesNotExist(term, this.commitAfterLookup);
    } else if (this.pendingSearch) {
      this.search(true);
    }
  }

  constructor() {
    this._destroyRef.onDestroy(() => clearTimeout(this.blurTimer));
    inject(OrganizerSession).suspensionChanges.pipe(takeUntilDestroyed()).subscribe(paused =>
      this.suspendSearch(paused));
    // Initialize from initialTitle input
    effect(() => {
      const initial = this.initialTitle();
      // A null model is also the acknowledgement of uncommitted typing. Keep the text.
      if (initial) untracked(() => {
        if (this.matches(initial)) return;
        this.ambiguous.set(false);
        clearTimeout(this.blurTimer);
        this.cancelExactTitleLookup();
        this.cancelSearch();
        this._pendingBlur.set(false);
        this.suggestions.set([]);
        this.closeDropdown();
        this.searchTerm.set(initial.name);
        this.selectedTitle.set(initial);
      });
    });

    effect(() => {
      const result = this._searchResult();
      if (!result) return;
      const currentTerm = this.searchTerm().trim();
      if (
        result.searchTerm !== currentTerm ||
        this._exactTitleLookupErrorTerm === currentTerm
      ) {
        return;
      }
      if (this._exactTitleLookupInProgress) return;

      if (this.freshTerm === currentTerm && result.isSearching) return;
      if (result.error) {
        this.suggestions.set([]);
        this.searching.set(false);
        this.searchError.set(true);
        this.searchSucceeded.set(false);
        this.hasNextPage.set(false);
        this.loadingMore.set(false);
        this.showDropdown.set(currentTerm.length > 0);
        return;
      }

      if (!result.isSearching) this.freshTerm = null;
      const paging = untracked(this.loadingMore);
      if (paging && result.isSearching) return;
      if (paging) this.loadingMore.set(false);
      this.suggestions.set(result.titles);
      this.searching.set(result.isSearching);
      this.searchError.set(false);
      this.searchSucceeded.set(!result.isSearching);
      this.hasNextPage.set(result.hasNextPage);
      this._endCursor.set(result.endCursor);
      this.showDropdown.set(
        this.isFocused() &&
          (result.titles.length > 0 || result.isSearching || currentTerm.length > 0),
      );

      if (!paging) {
        this.navigated = false;
        this.highlightedIndex.set(-1);
      }

      if (this.pendingEntry === currentTerm && !result.isSearching) {
        this.pendingEntry = null;
        this._pendingBlur.set(false);
        this.verifyExactTitleDoesNotExist(currentTerm);
      } else if (this._pendingBlur() && !result.isSearching) {
        untracked(() => this.resolveBlur());
      }
    });
  }

  protected onSearchInput(event: Event): void {
    clearTimeout(this.blurTimer);
    const value = (event.target as HTMLInputElement).value;
    const term = value.trim();
    if (term && term === this.selectedTitle()?.name.trim()) {
      this.searchTerm.set(value);
      return;
    }
    this.ambiguous.set(false);
    // Equivalent spelling must not restart the debounce, downgrade a fresh
    // request to cache-first or clear the explicit Retry after a failure.
    if (term && term === this.searchTerm().trim() &&
        (this.freshTerm === term || this.pendingEntry === term || (this.paused && this.pendingSearch) ||
          this._exactTitleLookupInProgress || this.resumeExact)) {
      this.searchTerm.set(value);
      this._pendingBlur.set(false);
      return;
    }
    this.searchTerm.set(value);
    const selection = this.selectedTitle();
    if (selection && selection.name !== value) {
      this.selectedTitle.set(null);
      this.selectTitle.emit({ name: '' });
    }
    this.search();
    this.highlightedIndex.set(-1);
    this.suggestions.set([]);
    this.searching.set(value.trim().length > 0);
    this.searchError.set(false);
    this.searchSucceeded.set(false);
    this.loadingMoreError.set(false);
    this._pendingBlur.set(false);
    this._verifiedNoExactMatch.set(null);
    this._exactTitleLookupErrorTerm = null;
    this.cancelExactTitleLookup();
  }

  protected onFocus(): void {
    clearTimeout(this.blurTimer);
    if (this._pendingBlur()) {
      this._pendingBlur.set(false);
      if (this.resumeExact && !this.commitAfterLookup) {
        this.resumeExact = false;
        this.pendingSearch = true;
      }
      if (this._exactTitleLookupInProgress && !this.commitAfterLookup) {
        this.cancelExactTitleLookup();
        this.searching.set(false);
        this.searchSucceeded.set(true);
      }
    }
    this.isFocused.set(true);
    const term = this.searchTerm().trim();
    if (this.selectedTitle() || this.paused || this.pendingSearch || this._exactTitleLookupInProgress) return;
    if (this.freshTerm === term || this._exactTitleLookupErrorTerm === term) {
      this.showDropdown.set(true);
      return;
    }
    // Show dropdown immediately if we have suggestions
    if (this.suggestions().length > 0) {
      this.showDropdown.set(true);
    }

    if (this._queryRef && this.searchSucceeded()) {
      this.showDropdown.set(this.suggestions().length > 0 || term.length > 0);
      return;
    }
    this.search();
  }

  protected onKeyDown(event: KeyboardEvent): void {
    const suggestions = this.suggestions();

    if (event.key === 'Escape') {
      this.pendingEntry = null;
      this.resumeExact = false;
      this._pendingBlur.set(false);
      if (this._exactTitleLookupInProgress) {
        this.cancelExactTitleLookup();
        this.searching.set(false);
        this.searchSucceeded.set(true);
      }
    }

    if (event.key === 'Tab') {
      if (this.searching() || this.searchError() || this.pendingSearch) return;
      if (this.navigated && this.showDropdown() && suggestions.length > 0) {
        const index = this.highlightedIndex();
        if (index >= 0 && index < suggestions.length) {
          this.onSelectTitle(suggestions[index]);
        }
        return;
      }

      // Tab may move focus, but the suggestion page cannot prove uniqueness.
      if (this.searchTerm().trim() && !this.selectedTitle()) {
        this._pendingBlur.set(true);
        this.resolveBlur();
      }
      return;
    }

    if (
      event.key === 'Enter' &&
      (!this.showDropdown() || this.suggestions().length === 0)
    ) {
      event.preventDefault();
      this.onManualEntry();
      return;
    }

    if (!this.showDropdown() || suggestions.length === 0) {
      return;
    }

    switch (event.key) {
      case 'ArrowDown':
        this.navigated = true;
        event.preventDefault();
        this.highlightedIndex.update((current) =>
          current < suggestions.length - 1 ? current + 1 : 0,
        );
        break;
      case 'ArrowUp':
        this.navigated = true;
        event.preventDefault();
        this.highlightedIndex.update((current) =>
          current > 0 ? current - 1 : suggestions.length - 1,
        );
        break;
      case 'Enter':
        event.preventDefault();
        const index = this.highlightedIndex();
        if (index >= 0 && index < suggestions.length) {
          this.onSelectTitle(suggestions[index]);
        } else {
          this.onManualEntry();
        }
        break;
      case 'Escape':
        event.preventDefault();
        this.closeDropdown();
        break;
    }
  }

  protected onSelectTitle(title: ITitle): void {
    if (!title.id || !title.value) return;
    this.ambiguous.set(false);
    clearTimeout(this.blurTimer);
    const selected = { id: title.id, name: title.value };
    this._pendingBlur.set(false);
    this._verifiedNoExactMatch.set(null);
    this.cancelExactTitleLookup();
    this.cancelSearch();
    this.suggestions.set([]);
    this.selectedTitle.set(selected);
    this.searchTerm.set(title.value);
    this.selectTitle.emit(selected);
    this.closeDropdown();
  }

  protected onManualEntry(): void {
    if (this.selectedTitle() || this.paused || this.ambiguous()) return;
    const term = this.searchTerm().trim();
    if (
      term.length === 0 ||
      this.searching() ||
      !this.searchSucceeded() ||
      this.searchError()
    ) {
      return;
    }

    if (this._verifiedNoExactMatch() !== term) {
      this.verifyExactTitleDoesNotExist(term);
      return;
    }

    this._pendingBlur.set(false);
    this._verifiedNoExactMatch.set(null);
    const selected = { name: term };
    this.proposal = selected;
    this.cancelSearch();
    this.suggestions.set([]);
    this.selectedTitle.set(selected);
    this.selectTitle.emit(selected);
    this.closeDropdown();
  }

  protected onBlur(): void {
    clearTimeout(this.blurTimer);
    this.isFocused.set(false);
    // Use setTimeout to ensure mousedown events on dropdown items complete first
    // and wait longer than the debounce time to allow search to complete
    this.blurTimer = setTimeout(() => {
      this._pendingBlur.set(true);
      this.resolveBlur();
    }, 400); // Increased from 150ms to 400ms to allow debounced search (300ms) to complete
  }

  protected onRetrySearch(): void {
    if (this.paused || !this.searchError() || this._exactTitleLookupInProgress || this.selectedTitle()) return;
    const term = this.searchTerm().trim();
    if (term && this.pendingEntry === term && this._exactTitleLookupErrorTerm === term) {
      this.pendingEntry = null;
      this._pendingBlur.set(false);
      this._exactTitleLookupErrorTerm = null;
      this.verifyExactTitleDoesNotExist(term);
      return;
    }
    this.cancelExactTitleLookup();
    this._verifiedNoExactMatch.set(null);
    this._exactTitleLookupErrorTerm = null;
    this.searching.set(true);
    this.searchError.set(false);
    this.searchSucceeded.set(false);
    this.showDropdown.set(true);
    this.search(this.freshTerm === this.searchTerm().trim());
  }

  protected closeDropdown(): void {
    this.navigated = false;
    this.showDropdown.set(false);
    this.searching.set(false);
    this.highlightedIndex.set(-1);
  }

  protected onClear(): void {
    this.ambiguous.set(false);
    clearTimeout(this.blurTimer);
    this.cancelSearch();
    this._pendingBlur.set(false);
    this._verifiedNoExactMatch.set(null);
    this._exactTitleLookupErrorTerm = null;
    this.cancelExactTitleLookup();
    this.searchTerm.set('');
    this.searchSucceeded.set(false);
    this.searchError.set(false);
    this.closeDropdown();
    this.selectedTitle.set(null);
    this.suggestions.set([]);
    this.selectTitle.emit({ name: '' });
  }

  protected onScroll(event: Event): void {
    const element = event.target as HTMLElement;
    const atBottom = element.scrollHeight - element.scrollTop <= element.clientHeight + 50;

    if (
      atBottom &&
      this.hasNextPage() &&
      !this.loadingMore() &&
      !this.searching() &&
      this._queryRef
    ) {
      this.loadMoreSuggestions();
    }
  }

  protected onRetryLoadMore(): void {
    this.loadMoreSuggestions();
  }

  private resolveBlur(): void {
    if (this.paused || !this._pendingBlur()) return;
    if (this._exactTitleLookupInProgress) return;

    const term = this.searchTerm().trim();
    if (!term || this.selectedTitle()) {
      this._pendingBlur.set(false);
      this.closeDropdown();
      return;
    }

    if (this.searchError()) {
      this.showDropdown.set(true);
      return;
    }

    if (this.searching() || !this.searchSucceeded()) {
      if (!this.searching()) {
        this._pendingBlur.set(false);
        this.closeDropdown();
      }
      return;
    }

    if (this._verifiedNoExactMatch() === term || this.ambiguous()) {
      this._pendingBlur.set(false);
      this.closeDropdown();
    } else {
      // Blur can resolve an existing ID, but must never commit a new name.
      this.verifyExactTitleDoesNotExist(term, false);
    }
  }

  private verifyExactTitleDoesNotExist(term: string, commit = true): void {
    this.commitAfterLookup = commit;
    const lookupId = ++this._exactTitleLookupId;
    this._exactTitleLookupInProgress = true;
    this.searching.set(true);
    this.searchSucceeded.set(false);
    this.searchError.set(false);
    this.showDropdown.set(true);

    this.matchQuery
      .fetch({
        variables: { value: term },
        // A later edit can return to the same spelling before the old check settles.
        fetchPolicy: 'no-cache',
        context: { queryDeduplication: false },
      })
      .pipe(timeout(10000), take(1), takeUntilDestroyed(this._destroyRef))
      .subscribe({
        next: (result) => {
          if (lookupId !== this._exactTitleLookupId || this.searchTerm().trim() !== term) {
            return;
          }
          const connection = result.data?.refTestTitles;
          if (result.error || !Array.isArray(connection?.edges) ||
              connection.pageInfo?.hasNextPage !== false ||
              connection.totalCount !== connection.edges.length ||
              connection.edges.some(edge => !edge?.node?.id || !edge.node.value)) {
            this.showExactTitleLookupError();
            return;
          }
          const exactTitle = connection.edges[0]?.node;
          this._exactTitleLookupInProgress = false;
          this.searching.set(false);
          this.searchError.set(false);
          this.searchSucceeded.set(true);
          if (connection.totalCount > 1) {
            // A failed proof cleared the menu. Keep explicit choices available on Retry.
            if (!this.suggestions().length) {
              this.detachWatch();
              this.hasNextPage.set(false);
              this.highlightedIndex.set(-1);
              this.suggestions.set(connection.edges.map(({ node }) => ({ id: node.id, value: node.value })));
            }
            this.ambiguous.set(true);
            this._pendingBlur.set(false);
            this._verifiedNoExactMatch.set(null);
            this.showDropdown.set(this.isFocused());
            return;
          }
          if (exactTitle) {
            this._verifiedNoExactMatch.set(null);
            this.onSelectTitle(exactTitle);
            return;
          }

          if (connection.edges.length) {
            this.showExactTitleLookupError();
            return;
          }
          this._verifiedNoExactMatch.set(term);
          if (commit) this.onManualEntry();
          else {
            this._pendingBlur.set(false);
            this.closeDropdown();
          }
        },
        error: () => {
          if (lookupId === this._exactTitleLookupId && this.searchTerm().trim() === term) {
            this.showExactTitleLookupError();
          }
        },
      });
  }

  private showExactTitleLookupError(): void {
    this._exactTitleLookupErrorTerm = this.searchTerm().trim();
    this.pendingEntry = this.commitAfterLookup ? this._exactTitleLookupErrorTerm : null;
    this._exactTitleLookupInProgress = false;
    this.searching.set(false);
    this.searchError.set(true);
    this.searchSucceeded.set(false);
    this.suggestions.set([]);
    this.showDropdown.set(true);
  }

  private cancelExactTitleLookup(): void {
    this._exactTitleLookupId += 1;
    this._exactTitleLookupInProgress = false;
  }

  private loadMoreSuggestions(): void {
    if (this.paused || !this._queryRef || this.loadingMore() || this.freshTerm !== null ||
        !this.hasNextPage() || !this._endCursor()) return;

    this.loadingMore.set(true);
    this.loadingMoreError.set(false);
    const query = this._queryRef;
    void query
      .fetchMore({
        variables: { after: this._endCursor() },
        updateQuery: (previous, { fetchMoreResult }) => {
          const page = fetchMoreResult.refTestTitles;
          if (this._queryRef !== query || !page) return previous;
          const edges = [...(previous.refTestTitles?.edges ?? []), ...(page.edges ?? [])];
          const unique = new Map(edges.map(edge => [edge.node.id, edge]));
          return { ...fetchMoreResult, refTestTitles: { ...page, edges: [...unique.values()] } };
        },
      })
      .catch(() => {
        if (this._queryRef !== query) return;
        this.loadingMore.set(false);
        this.loadingMoreError.set(true);
      });
  }
}

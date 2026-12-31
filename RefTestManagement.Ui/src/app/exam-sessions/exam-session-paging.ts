import { Component, computed, input, linkedSignal, output, resource, Signal, untracked } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import type { SessionDetail, SessionDirectory } from './exam-session-data';

type Page = SessionDirectory | SessionDetail;
type Batch<T> = {
  page: T;
  updated: Date;
  changed: boolean;
  appendFailed: boolean;
  cursors: string[];
};

function connection(page: Page) {
  return 'roster' in page ? page.roster : page;
}

const changed = 'EXAM_SESSION_CHANGED';

// Keep the server's whole-session summary. Scores and operational fields travel together
// in each row, and a roster with results must never be joined to a restricted one.
function append<T extends Page>(previous: T, next: T): T {
  const before = connection(previous);
  const after = connection(next);
  const ids = new Set([...before.nodes, ...after.nodes].map(row => row.id));
  const count = before.nodes.length + after.nodes.length;
  if (before.totalCount !== after.totalCount || !after.nodes.length || ids.size !== count ||
      count > after.totalCount || after.pageInfo.hasNextPage !== (count < after.totalCount)) {
    throw new Error(changed);
  }

  if ('roster' in previous && 'roster' in next) {
    // Withdrawal and erasure can hide a row without changing the session version.
    if (previous.id !== next.id || previous.version !== next.version ||
        previous.roster.summary.excludedCount !== next.roster.summary.excludedCount ||
        ('gradedCount' in previous.roster.summary) !== ('gradedCount' in next.roster.summary)) {
      throw new Error(changed);
    }
    return {
      ...next,
      roster: { ...next.roster, nodes: [...previous.roster.nodes, ...next.roster.nodes] },
    };
  }
  if ('nodes' in previous && 'nodes' in next) {
    return { ...next, nodes: [...previous.nodes, ...next.nodes] };
  }
  throw new Error(changed);
}

/** Component-local only. A refresh starts from the first cursor and replaces all
 * visible batches together. Neither the rows nor their cursors enter the Apollo cache. */
export function sessionPaging<C, T extends Page | null>(
  context: Signal<C | undefined>,
  online: Signal<boolean>,
  fetch: (context: C, after: string | null) => Promise<T>,
) {
  const params = computed(() => online() ? context() : undefined);
  const depth = linkedSignal({ source: context, computation: () => 1 });
  const pending = linkedSignal({ source: params, computation: (): Batch<T> | undefined => undefined });

  const pages = resource({
    params,
    loader: async ({ params, abortSignal }): Promise<Batch<T>> => {
      const previous = untracked(pending);
      const target = untracked(depth) + (previous ? 1 : 0);

      async function read(start?: Batch<T>): Promise<Batch<T>> {
        let page = start?.page;
        const cursors = [...(start?.cursors ?? [])];
        for (let batch = cursors.length + 1; ; batch++) {
          abortSignal.throwIfAborted();
          const next = await fetch(params, cursors.at(-1) ?? null);
          abortSignal.throwIfAborted();
          const combined = page && next ? append(page, next) : next;
          const info = combined && connection(combined).pageInfo;
          if (info?.hasNextPage) {
            if (!info.endCursor || cursors.includes(info.endCursor)) throw new Error(changed);
            cursors.push(info.endCursor);
          }
          if (!info?.hasNextPage || batch >= target) {
            depth.set(combined ? batch : 1);
            return {
              page: combined, cursors, updated: new Date(), changed: false, appendFailed: false,
            };
          }
          page = combined;
        }
      }

      try {
        return await read(previous);
      } catch (error) {
        abortSignal.throwIfAborted();
        if (error instanceof Error && error.message === changed) {
          // A write raced the read. Retry once from the beginning with fresh cursors.
          return { ...await read(), changed: true };
        }
        if (!previous || (error instanceof Error && error.message === 'EXAM_SESSION_DENIED')) {
          throw error;
        }
        return { ...previous, appendFailed: true };
      } finally {
        if (!abortSignal.aborted) pending.set(undefined);
      }
    },
  });

  function loadMore() {
    if (!pages.hasValue() || pages.isLoading() || !params()) return;
    const batch = pages.value();
    if (!batch.page || !connection(batch.page).pageInfo.hasNextPage) return;
    if (pages.reload()) pending.set(batch);
  }

  return { pages, loadMore, appending: computed(() => !!pending()) };
}

@Component({
  selector: 'app-session-paging',
  imports: [TranslatePipe],
  template: `
    <div class="mt-6 text-center">
      <p #progress tabindex="-1" class="mb-4 text-sm text-neutral-600" role="status" aria-atomic="true">
        {{ label() + '.showing' | translate: { displayed: displayed(), total: total() } }}
      </p>
      @if (hasNext()) {
        @if (failed()) {
          <p role="alert" class="mb-3 text-sm text-red-700">{{ label() + '.loadFailed' | translate }}</p>
        }
        <button type="button" [disabled]="disabled() || appending()" (click)="progress.focus({ preventScroll: true }); more.emit()"
          class="mx-auto flex items-center gap-2 rounded-lg bg-primary-600 px-6 py-3 font-medium text-white transition-colors hover:bg-primary-700 focus-visible:ring-2 focus-visible:ring-primary-500 focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:opacity-50">
          @if (appending()) {
            <span aria-hidden="true" class="size-5 rounded-full border-b-2 border-white motion-safe:animate-spin"></span>
          }
          {{ (appending() ? label() + '.loading' : failed() ? 'common.retry' : label() + '.loadMore') | translate }}
        </button>
      }
    </div>
  `,
})
export class SessionPaging {
  readonly label = input.required<'examDirectory' | 'examDetail'>();
  readonly displayed = input.required<number>();
  readonly total = input.required<number>();
  readonly hasNext = input.required<boolean>();
  readonly disabled = input.required<boolean>();
  readonly appending = input.required<boolean>();
  readonly failed = input.required<boolean>();
  readonly more = output<void>();
}

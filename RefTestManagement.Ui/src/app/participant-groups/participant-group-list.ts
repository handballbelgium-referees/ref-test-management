import {
  Component, computed, Directive, effect, ElementRef, inject, input, linkedSignal, output, Signal, untracked, viewChild,
} from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { ParticipantGroupPurpose } from '../../../graphql/generated';
import { IsolatedBannerManager } from '../services/banner';
import { Banner } from '../shared/components/banner/banner';
import {
  GroupError, type GroupErrorCode, type GroupItem, type GroupMemberPage, type GroupPage, ParticipantGroupData,
} from './participant-group-data';

/** Only the visible screen owns a page. A changed request invalidates both its page and its pending callbacks. */
@Directive()
export abstract class GroupPanel<TSource, TPage extends GroupPage | GroupMemberPage> {
  readonly purpose = input<ParticipantGroupPurpose>('MAINTENANCE');
  readonly refresh = input(0);
  readonly busy = input(false);
  readonly loaded = output<void>();
  readonly stale = output<void>();
  readonly error = output<GroupErrorCode>();

  protected readonly data = inject(ParticipantGroupData);
  protected readonly notices = new IsolatedBannerManager();
  protected readonly maintenance = computed(() => this.purpose() === 'MAINTENANCE');
  protected readonly access = computed(() => this.data.accessKey(this.purpose()));
  protected abstract readonly source: Signal<TSource>;
  protected abstract read(
    purpose: ParticipantGroupPurpose, source: TSource, offset: number, limit: number,
  ): Promise<TPage | null>;

  private readonly translate = inject(TranslateService);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private readonly limit = 20;
  private readonly context = computed(() => {
    const access = this.access();
    return access ? { access, purpose: this.purpose(), source: this.source(), refresh: this.refresh() } : null;
  });
  private readonly request = linkedSignal(() => ({ context: this.context(), offset: 0 }));
  protected readonly offset = computed(() => this.request().offset);
  protected readonly page = linkedSignal({ source: this.request, computation: (): TPage | null => null });
  protected readonly failed = linkedSignal({ source: this.request, computation: () => false });
  protected readonly disabled = computed(() => this.busy() || !this.page());

  constructor() {
    effect(cleanup => {
      const current = this.request();
      const context = current.context;
      let active = true;
      cleanup(() => active = false);
      const valid = () => active && current === this.request();
      untracked(() => {
        this.notices.clear();
        if (!context) return;
        this.read(context.purpose, context.source, current.offset, this.limit).then(page => {
          if (!valid() || !page) return;
          this.page.set(page);
          this.loaded.emit();
        }, reason => {
          if (!valid()) return;
          const code = reason instanceof GroupError ? reason.code : 'GROUP_UNAVAILABLE';
          if (code === 'GROUP_STALE') this.stale.emit();
          else if (code === 'GROUP_FORBIDDEN' || code === 'FEATURE_DISABLED' || code === 'SETTINGS_UNAVAILABLE') {
            this.error.emit(code);
          } else {
            this.failed.set(true);
            this.notices.error(this.translate.instant('groupPanels.unavailable'), '', 0);
          }
        });
      });
    });
  }

  protected retry(offset = this.offset()) {
    if (!this.access() || this.data.saving()) return;
    // Paging and retry remove their trigger while the next page is loading.
    if (this.failed() || offset !== this.offset()) this.panel()?.nativeElement.focus();
    this.request.set({ context: this.context(), offset });
  }

  protected move(direction: 1 | -1) {
    if (this.disabled() || (direction > 0 ? !this.page()?.hasMore : !this.offset())) return;
    this.retry(this.offset() + direction * this.limit);
  }
}

@Component({
  selector: 'app-participant-group-list',
  imports: [Banner, TranslatePipe],
  templateUrl: './participant-group-list.html',
  host: { class: 'block min-w-0' },
})
export class ParticipantGroupList extends GroupPanel<string, GroupPage> {
  readonly opened = output<GroupItem>();
  readonly create = output<void>();
  protected readonly search = linkedSignal({ source: this.access, computation: () => '' });
  protected readonly source = linkedSignal({ source: this.access, computation: () => '' });

  protected read(purpose: ParticipantGroupPurpose, term: string, offset: number, limit: number) {
    return this.data.list(purpose, term, offset, limit);
  }

  protected find() {
    if (this.busy() || !this.access()) return;
    this.source.set(this.search().trim());
    this.retry(0);
  }

  protected open(item: GroupItem) {
    if (!this.disabled() && this.page()?.items.includes(item)) this.opened.emit(item);
  }
}

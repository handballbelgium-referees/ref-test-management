import {
  afterNextRender, Component, computed, DestroyRef, effect, ElementRef, inject, Injector, input, output,
  signal, untracked, viewChild,
} from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import {
  GroupError, type GroupItem, ParticipantGroupData,
} from '../../../participant-groups/participant-group-data';
import { ParticipantGroupList } from '../../../participant-groups/participant-group-list';
import { ParticipantGroupMembers, type MemberPick } from '../../../participant-groups/participant-group-members';
import { IsolatedBannerManager } from '../../../services/banner';
import { Banner } from '../../../shared/components/banner/banner';
import { reviewRoster, type RosterDraft, type RosterSelection } from '../roster/roster-draft';
import { RosterPreview } from '../roster/roster-preview';
import {
  canSelect, groupRosterDraft, proposedCount, proposeRoster, selectedRoster,
  type GroupBatch, type GroupBinding, type GroupRosterDraft, type GroupRosterSelection,
} from './group-roster-adapter';

type Destination = 'SESSION' | 'STANDALONE';
const pageSize = 50;

@Component({
  selector: 'app-group-picker',
  templateUrl: './group-picker.html',
  imports: [ParticipantGroupList, ParticipantGroupMembers, RosterPreview, Banner, TranslatePipe],
  providers: [ParticipantGroupData],
})
export class GroupPicker {
  readonly purpose = input.required<Destination>();
  readonly draft = input.required<GroupRosterDraft>();
  readonly valid = input(true);
  readonly isCurrent = input<() => boolean>(() => true);
  readonly reviewOnly = input(false);
  readonly apply = output<GroupRosterSelection>();
  readonly cancel = output<void>();
  readonly denied = output<void>();
  readonly stale = output<readonly string[]>();

  private readonly data = inject(ParticipantGroupData);
  private readonly translate = inject(TranslateService);
  private readonly injector = inject(Injector);
  private readonly dialog = viewChild<ElementRef<HTMLDialogElement>>('dialog');
  private opening?: { actor: object; purpose: Destination; draft: GroupRosterDraft };
  private proposal?: GroupRosterDraft;
  protected readonly active = signal(false);
  protected readonly busy = signal(false);
  protected readonly notices = new IsolatedBannerManager();
  protected readonly group = signal<GroupItem | null>(null);
  protected readonly preview = signal<RosterDraft | null>(null);
  protected readonly batches = signal<ReadonlyMap<string, GroupBatch>>(new Map());
  protected readonly selected = computed(() => [...this.batches().values()]);
  protected readonly total = computed(() => proposedCount(this.batches()));
  protected readonly selectedIds = computed(() =>
    new Set(this.batches().get(this.group()?.id ?? '')?.picks.map(pick => pick.member.id)));
  private ended = false;

  constructor() {
    effect(() => {
      const purpose = this.purpose();
      const actor = this.data.accessKey(purpose);
      const draft = this.draft();
      const valid = this.valid() && this.isCurrent()();
      untracked(() => {
        if (this.ended) return;
        if (this.opening && this.opening.purpose !== purpose) return this.dismiss();
        if (!actor) return this.deny();
        // A role change can rotate the key while import remains authorized. Cancel
        // only this selection. The creator separately clears the draft on identity change.
        if (!valid || (this.opening && (this.opening.actor !== actor || this.opening.draft !== draft))) {
          return this.dismiss();
        }
        if (!this.opening) {
          this.opening = { actor, purpose, draft };
          this.active.set(true);
          if (this.reviewOnly()) this.review();
        }
      });
    });
    afterNextRender(() => {
      if (!this.current()) return;
      this.dialog()?.nativeElement.showModal?.();
      this.focus();
    });
    effect(cleanup => {
      if (!this.active()) return;
      const batches = this.batches();
      const expiry = Math.min(...this.selected().flatMap(batch =>
        batch.picks.map(pick => Date.parse(pick.member.expiresAtUtc))));
      if (!Number.isFinite(expiry)) return;
      let timer: ReturnType<typeof setTimeout>;
      const check = () => {
        if (!this.current() || batches !== this.batches()) return;
        const remaining = expiry - Date.now();
        if (remaining > 0) timer = setTimeout(check, Math.min(remaining, 2_147_483_647));
        else this.expireBatches();
      };
      untracked(check);
      cleanup(() => clearTimeout(timer));
    });
    inject(DestroyRef).onDestroy(() => this.clear());
  }

  private focus() {
    afterNextRender(() => {
      if (this.ended) return;
      const dialog = this.dialog()?.nativeElement;
      const region = dialog?.querySelector<HTMLElement>('[role=region]');
      if (region) region.scrollTop = 0;
      dialog?.querySelector<HTMLElement>('#group-picker-title')?.focus();
    }, { injector: this.injector });
  }

  private current(): boolean {
    if (this.ended || !this.opening) return false;
    const actor = this.data.accessKey(this.opening.purpose);
    if (!actor) {
      this.deny();
      return false;
    }
    if (actor !== this.opening.actor || this.draft() !== this.opening.draft || this.purpose() !== this.opening.purpose ||
        !this.valid() || !this.isCurrent()()) {
      this.dismiss();
      return false;
    }
    return true;
  }

  private clear() {
    if (this.ended) return;
    this.ended = true;
    this.active.set(false);
    this.data.close();
    this.notices.clear();
    this.opening = undefined;
    this.proposal = undefined;
    this.preview.set(null);
    this.group.set(null);
    this.batches.set(new Map());
    this.dialog()?.nativeElement.close?.();
  }

  protected dismiss(event?: Event) {
    event?.preventDefault();
    if (this.ended) return;
    this.clear();
    this.cancel.emit();
  }

  protected deny() {
    if (this.ended) return;
    this.clear();
    this.denied.emit();
  }

  protected directory() {
    if (!this.current() || this.busy()) return;
    // A selected batch can expire in the background while an unrelated search is loading.
    // Keep that directory request alive if its component will stay on screen.
    if (this.group() || this.preview()) this.data.close();
    this.group.set(null);
    this.proposal = undefined;
    this.preview.set(null);
    this.notices.clear();
    this.focus();
  }

  protected open(item: GroupItem) {
    if (!this.current() || this.busy()) return;
    const previous = this.batches().get(item.id)?.group;
    if (previous && (previous.version !== item.version || previous.count !== item.count)) {
      return this.changed(previous);
    }
    this.notices.clear();
    this.group.set(item);
  }

  protected remove(group: GroupItem) {
    if (!this.current() || this.busy()) return;
    const remaining = new Map(this.batches());
    remaining.delete(group.id);
    this.batches.set(remaining);
    this.notices.clear();
  }

  private store(group: GroupItem, picks: readonly MemberPick[]) {
    const next = new Map(this.batches());
    if (picks.length) next.set(group.id, { group, picks });
    else next.delete(group.id);
    this.batches.set(next);
    this.notices.clear();
  }

  protected toggle(group: GroupItem, pick: MemberPick) {
    if (!this.current() || this.busy() || group !== this.group()) return;
    const previous = this.batches().get(group.id)?.picks ?? [];
    const picks = this.selectedIds().has(pick.member.id)
      ? previous.filter(entry => entry.member.id !== pick.member.id) : [...previous, pick];
    if (!canSelect(this.batches(), group, picks.length)) return this.warn('limit');
    this.store(group, picks);
  }

  protected async whole(group: GroupItem) {
    if (!this.current() || this.busy() || group !== this.group()) return;
    const selection = this.batches();
    if (this.selectedIds().size === group.count) return this.remove(group);
    if (!canSelect(selection, group, group.count)) return this.warn('limit');
    this.busy.set(true);
    this.notices.clear();
    const picks: MemberPick[] = [];
    const seen = new Set<string>();
    try {
      for (let offset = 0; offset < group.count; offset += pageSize) {
        const page = await this.data.members(this.purpose(), group, offset, pageSize);
        if (!this.current() || selection !== this.batches()) return;
        if (!page) throw new GroupError('GROUP_UNAVAILABLE');
        for (const [index, member] of page.items.entries()) {
          if (seen.has(member.id)) throw new GroupError('GROUP_STALE');
          seen.add(member.id);
          picks.push({ member, position: offset + index + 1 });
        }
      }
      if (picks.length !== group.count) throw new GroupError('GROUP_STALE');
      this.store(group, picks);
    } catch (reason) {
      if (this.current() && selection === this.batches()) this.failure(reason, group);
    } finally {
      this.busy.set(false);
    }
  }

  protected review() {
    if (!this.current() || this.busy() || (!this.total() && !this.draft().bindings.size)) return;
    this.data.close();
    this.notices.clear();
    this.group.set(null);
    this.proposal = proposeRoster(this.draft(), this.batches());
    this.preview.set(groupRosterDraft(this.proposal));
  }

  protected async accept(result: RosterSelection) {
    if (!this.current() || this.busy() || !this.proposal) return;
    const proposal = this.proposal;
    const selection = selectedRoster(proposal, result);
    const pages = new Map<string, { group: GroupItem; offset: number; bindings: GroupBinding[] }>();
    // Verify only pages containing retained members. The revision is checked on every
    // request. Never overwrite an intentional exam-only correction with the directory copy.
    for (const binding of selection.bindings.values()) {
      const { group, position } = binding;
      const offset = Math.floor((position - 1) / pageSize) * pageSize;
      const key = group.id + '/' + group.version + '/' + offset;
      const page = pages.get(key);
      if (page) page.bindings.push(binding);
      else pages.set(key, { group, offset, bindings: [binding] });
    }
    this.busy.set(true);
    this.notices.clear();
    let checking: GroupItem | undefined;
    try {
      for (const { group, offset, bindings } of pages.values()) {
        checking = group;
        const page = await this.data.members(this.purpose(), group, offset, pageSize);
        if (!this.current() || this.proposal !== proposal) return;
        if (!page) throw new GroupError('GROUP_UNAVAILABLE');
        for (const binding of bindings) {
          const member = page.items[binding.position - 1 - offset];
          if (!member || member.id !== binding.memberId || member.version !== binding.memberVersion ||
              member.expiresAtUtc !== binding.expiresAtUtc) throw new GroupError('GROUP_STALE');
        }
      }
      for (const binding of selection.bindings.values()) {
        if (!(Date.parse(binding.expiresAtUtc) > Date.now())) return this.changed(binding.group);
      }
      if (!reviewRoster(groupRosterDraft({ ...selection, capacity: proposal.capacity })).canApply) {
        return this.warn('changed');
      }
      if (!this.current() || this.proposal !== proposal) return;
      this.clear();
      this.apply.emit(selection);
    } catch (reason) {
      if (this.current() && this.proposal === proposal) this.failure(reason, checking);
    } finally {
      this.busy.set(false);
    }
  }

  private failure(reason: unknown, group?: GroupItem) {
    const code = reason instanceof GroupError ? reason.code : 'GROUP_UNAVAILABLE';
    if (code === 'GROUP_STALE') this.changed(group);
    else if (code === 'GROUP_FORBIDDEN' || code === 'FEATURE_DISABLED' || code === 'SETTINGS_UNAVAILABLE') this.deny();
    else this.warn('unavailable');
  }

  private expireBatches() {
    const now = Date.now();
    const remaining = new Map(this.batches());
    for (const [key, batch] of remaining) {
      if (batch.picks.some(pick => !(Date.parse(pick.member.expiresAtUtc) > now))) remaining.delete(key);
    }
    this.batches.set(remaining);
    this.changed();
  }

  protected changed(group?: GroupItem) {
    if (!this.current()) return;
    this.busy.set(false);
    if (group) {
      const affected = [...this.draft().bindings]
        .filter(([, binding]) => binding.group.id === group.id && binding.group.version === group.version)
        .map(([key]) => key);
      if (affected.length) {
        this.clear();
        this.stale.emit(affected);
        return;
      }
      this.remove(group);
    }
    this.directory();
    this.warn('changed');
  }

  private warn(key: 'limit' | 'changed' | 'unavailable') {
    this.notices.clear();
    this.notices.warning(this.translate.instant('groupPicker.' + key), '', 0);
    this.focus();
  }
}

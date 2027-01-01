import { afterNextRender, Component, effect, ElementRef, input, output, untracked, viewChild } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import type { ParticipantGroupPurpose } from '../../../graphql/generated';
import { Banner } from '../shared/components/banner/banner';
import { LocalizedDate } from '../shared/pipes/localized-date';
import type { GroupItem, GroupMember, GroupMemberPage } from './participant-group-data';
import { GroupPanel } from './participant-group-list';

export interface MemberPick {
  readonly member: GroupMember;
  /** A one-based position across all pages in this group. */
  readonly position: number;
}

@Component({
  selector: 'app-participant-group-members',
  imports: [Banner, LocalizedDate, TranslatePipe],
  templateUrl: './participant-group-members.html',
  host: { class: 'block min-w-0' },
})
export class ParticipantGroupMembers extends GroupPanel<GroupItem, GroupMemberPage> {
  readonly group = input.required<GroupItem>();
  readonly selectedIds = input<ReadonlySet<string>>(new Set());
  readonly close = output<void>();
  readonly add = output<void>();
  readonly rename = output<void>();
  readonly retire = output<void>();
  readonly correct = output<GroupMember>();
  readonly renew = output<GroupMember>();
  readonly remove = output<GroupMember>();
  readonly whole = output<void>();
  readonly picked = output<MemberPick>();
  protected readonly actions = ['correct', 'renew', 'remove'] as const;
  protected readonly source = this.group;
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');

  constructor() {
    super();
    afterNextRender(() => this.heading()?.nativeElement.focus());

    // A membership can expire while this tab is open, well before daily cleanup.
    effect(cleanup => {
      const current = this.page();
      if (!current?.items.length) return;
      const expires = Math.min(...current.items.map(item => Date.parse(item.expiresAtUtc)));
      let timer: ReturnType<typeof setTimeout>;
      const check = () => {
        if (this.page() !== current) return;
        const remaining = expires - Date.now();
        if (remaining > 0) timer = setTimeout(check, Math.min(remaining, 2_147_483_647));
        else this.expired();
      };
      untracked(check);
      cleanup(() => clearTimeout(timer));
    });
  }

  protected read(purpose: ParticipantGroupPurpose, group: GroupItem, offset: number, limit: number) {
    return this.data.members(purpose, group, offset, limit);
  }

  private expired() {
    this.page.set(null);
    this.stale.emit();
  }

  private current(): boolean {
    if (this.disabled()) return false;
    // A suspended tab may process a click before its overdue timeout.
    if (this.page()?.items.some(member => !(Date.parse(member.expiresAtUtc) > Date.now()))) {
      this.expired();
      return false;
    }
    return true;
  }

  protected manage(action: 'add' | 'rename' | 'retire') {
    if (this.maintenance() && this.current()) this[action].emit();
  }

  protected edit(action: 'correct' | 'renew' | 'remove', member: GroupMember) {
    if (this.maintenance() && this.current() && this.page()?.items.includes(member)) this[action].emit(member);
  }

  protected chooseAll() {
    if (!this.maintenance() && this.current() && this.group().count > 0) this.whole.emit();
  }

  protected pick(member: GroupMember, index: number) {
    if (!this.maintenance() && this.current() && this.page()?.items[index] === member) {
      this.picked.emit({ member, position: this.offset() + index + 1 });
    }
  }
}

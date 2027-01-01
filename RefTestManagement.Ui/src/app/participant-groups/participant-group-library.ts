import {
  afterNextRender, Component, computed, DestroyRef, DOCUMENT, effect, ElementRef, inject, Injector,
  linkedSignal, signal, untracked, viewChild,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { Auth } from '../auth/services/auth';
import { IsolatedBannerManager } from '../services/banner';
import { Banner } from '../shared/components/banner/banner';
import { GroupError, GroupItem, GroupMember, GroupReceipt, ParticipantGroupData } from './participant-group-data';
import { GroupEdit, ParticipantGroupEditor, validGroupEdit } from './participant-group-editor';
import { ParticipantGroupList } from './participant-group-list';
import { ParticipantGroupMembers } from './participant-group-members';
import { MemberEdit, ParticipantMemberEditor, validMemberEdit } from './participant-member-editor';

type Edit = GroupEdit | MemberEdit;

@Component({
  selector: 'app-participant-group-library',
  imports: [Banner, ParticipantGroupList, ParticipantGroupMembers, ParticipantGroupEditor, ParticipantMemberEditor,
    RouterLink, TranslatePipe],
  providers: [ParticipantGroupData],
  templateUrl: './participant-group-library.html',
})
export class ParticipantGroupLibrary {
  private readonly data = inject(ParticipantGroupData);
  private readonly session = inject(Auth).session;
  private readonly destroyRef = inject(DestroyRef);
  private readonly translate = inject(TranslateService);
  private readonly injector = inject(Injector);
  private readonly document = inject(DOCUMENT);
  private opener: HTMLElement | null = null;
  private readonly dialog = viewChild<ElementRef<HTMLDialogElement>>('dialog');
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  protected readonly viewer = computed(() => this.data.accessKey('MAINTENANCE'));
  protected readonly blocked = signal(false);
  protected readonly available = computed(() => !!this.viewer() && !this.blocked());
  private readonly editable = computed(() => this.available() && this.data.canUse('MAINTENANCE'));
  protected readonly group = linkedSignal({ source: this.viewer, computation: (): GroupItem | null => null });
  protected readonly edit = linkedSignal({ source: this.viewer, computation: (): Edit | null => null });
  protected readonly ready = linkedSignal({ source: this.viewer, computation: () => false });
  protected readonly refresh = signal(0);
  protected readonly saving = signal(false);
  protected readonly notices = new IsolatedBannerManager();
  protected readonly problems = new IsolatedBannerManager();
  protected readonly valid = computed(() => {
    const draft = this.edit();
    return this.editable() && draft && (draft.kind === 'group' ? validGroupEdit(draft) : validMemberEdit(draft));
  });

  constructor() {
    if (this.session) this.destroyRef.onDestroy(this.session.onRetire(() => {
      this.blocked.set(true);
      this.clear();
    }));
    // Drop every open draft on a viewer change, even if the new account is also a manager.
    effect(cleanup => {
      if (!this.viewer()) return;
      cleanup(() => untracked(() => {
        // The capability endpoint can still have a cached grant after a live refusal.
        // Returning to a granted state must never cause another automatic read.
        this.blocked.set(true);
        this.clear();
      }));
    });
  }

  private clear(): void {
    this.data.close();
    this.dismiss();
    this.notices.clear();
    this.saving.set(false);
    this.ready.set(false);
    this.group.set(null);
  }

  protected open(group: GroupItem | null): void {
    if (!this.editable() || this.edit() || this.saving()) return;
    this.clear();
    this.group.set(group);
    if (!group) this.focusHeading();
  }

  protected groupAction(action: GroupEdit['action']): void {
    const group = this.group();
    if (action === 'create' ? group : !group) return;
    this.begin({ kind: 'group', action, group, name: group?.name ?? '' });
  }

  protected memberAction(action: MemberEdit['action'], member: GroupMember | null = null): void {
    const group = this.group();
    if (!group || (action === 'add' ? !!member : !member)) return;
    this.begin({
      kind: 'member', action, group, member,
      contact: { firstName: member?.firstName ?? '', lastName: member?.lastName ?? '', email: member?.email ?? '' },
      storageAuthorized: false, needsConfirmation: false, confirmDistinct: false,
    });
  }

  private begin(draft: Edit): void {
    if (!this.editable() || !this.ready() || this.edit() || this.saving()) return;
    this.notices.clear();
    const active = this.document.activeElement;
    this.opener = active instanceof HTMLElement ? active : null;
    this.edit.set(draft);
    afterNextRender(() => {
      if (this.edit() === draft) this.dialog()?.nativeElement.showModal?.();
    }, { injector: this.injector });
  }

  protected change(draft: Edit): void {
    if (!this.editable() || this.saving() || !this.edit()) return;
    this.problems.clear();
    this.edit.set(draft);
  }

  protected cancel(event?: Event): void {
    event?.preventDefault();
    if (this.saving() || !this.editable()) return;
    const opener = this.opener;
    this.dismiss();
    afterNextRender(() => {
      if (this.editable() && !this.edit() && opener?.isConnected) opener.focus();
    }, { injector: this.injector });
  }

  private dismiss(): void {
    this.dialog()?.nativeElement.close?.();
    this.opener = null;
    this.edit.set(null);
    this.problems.clear();
  }

  protected async confirm(): Promise<void> {
    const draft = this.edit();
    if (!draft || this.saving() || !this.available() || !this.ready() || !this.valid()) return;
    if (draft.kind === 'member' && draft.member && !(Date.parse(draft.member.expiresAtUtc) > Date.now())) {
      this.stale();
      return;
    }
    this.saving.set(true);
    this.problems.clear();
    const lifetime = this.session?.lifetime;
    const current = () => {
      if (this.destroyRef.destroyed || this.edit() !== draft) return false;
      if (!lifetime?.aborted && this.editable()) return true;
      this.interrupted();
      return false;
    };
    try {
      const result = await this.write(draft);
      if (!current()) return;
      if (!result) return this.interrupted();
      this.clear();
      if (draft.action !== 'retire') {
        const name = draft.kind === 'group' ? draft.name.trim().normalize() : draft.group.name;
        const delta = draft.action === 'add' ? 1 : draft.action === 'remove' ? -1 : 0;
        this.group.set({ ...result, name, count: (draft.group?.count ?? 0) + delta });
      }
      this.notices.success(this.translate.instant('participantGroups.success.' + draft.action));
      this.focusHeading();
    } catch (reason) {
      if (!current()) return;
      this.saving.set(false);
      const code = reason instanceof GroupError ? reason.code : 'GROUP_OUTCOME_UNKNOWN';
      if (code === 'GROUP_STALE' || code === 'GROUP_OUTCOME_UNKNOWN') return this.reload(code);
      if (code === 'GROUP_FORBIDDEN' || code === 'FEATURE_DISABLED') return this.denied();
      if (code === 'SETTINGS_UNAVAILABLE') {
        this.problems.error(this.translate.instant('featureAccess.unavailable'), '', 0);
        return;
      }
      if (code === 'GROUP_CONFIRM_DISTINCT' && draft.kind === 'member') {
        this.edit.set({ ...draft, needsConfirmation: true, confirmDistinct: false });
        const review = this.edit();
        afterNextRender(() => {
          if (this.edit() === review && this.editable()) {
            this.dialog()?.nativeElement.querySelector<HTMLElement>('#group-distinct')?.focus();
          }
        }, { injector: this.injector });
      }
      this.problems.error(this.translate.instant('participantGroups.errors.' + code), '', 0);
    }
  }

  private interrupted(): void {
    this.saving.set(false);
    // Keep an unsent proposal, but require an explicit reload if the server may
    // already have committed. The session banner explains the interrupted write.
    if (this.session?.notice() === 'notSent') return;
    this.blocked.set(true);
    this.clear();
  }

  private write(draft: Edit): Promise<GroupReceipt | null> {
    if (draft.kind === 'group' && draft.action === 'create') return this.data.create({ name: draft.name.trim() });
    if (!draft.group) throw new GroupError('GROUP_INVALID');
    const source = { groupId: draft.group.id, expectedVersion: draft.group.version };
    if (draft.kind === 'group') return draft.action === 'retire' ? this.data.retire(source)
      : this.data.rename({ ...source, name: draft.name.trim() });
    const { member, contact, storageAuthorized } = draft;
    const details = {
      firstName: contact.firstName.trim(), lastName: contact.lastName.trim(), email: contact.email.trim(),
      storageAuthorized, confirmDistinct: draft.needsConfirmation && draft.confirmDistinct,
    };
    if (!member) return this.data.add({ ...source, ...details });
    const target = { ...source, memberId: member.id, expectedMemberVersion: member.version };
    if (draft.action === 'remove') return this.data.remove(target);
    if (draft.action === 'renew') return this.data.renew({ ...target, storageAuthorized });
    return this.data.correct({ ...target, ...details });
  }

  protected stale(): void {
    this.reload(this.saving() ? 'GROUP_OUTCOME_UNKNOWN' : 'GROUP_STALE');
  }

  private reload(code: 'GROUP_STALE' | 'GROUP_OUTCOME_UNKNOWN'): void {
    this.clear();
    this.refresh.update(value => value + 1);
    this.notices.warning(this.translate.instant('participantGroups.errors.' + code), '', 0);
    this.focusHeading();
  }

  protected denied(): void {
    this.clear();
    this.blocked.set(true);
    this.focusHeading();
  }

  protected retry(): void {
    if (this.data.canUse('MAINTENANCE')) this.blocked.set(false);
  }

  private focusHeading(): void {
    const viewer = this.viewer();
    afterNextRender(() => {
      if (viewer && viewer === this.viewer() && !this.session?.locked()) this.heading()?.nativeElement.focus();
    }, { injector: this.injector });
  }
}

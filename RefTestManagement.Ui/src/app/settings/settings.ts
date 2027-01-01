import { Component, computed, DestroyRef, ElementRef, inject, linkedSignal, viewChild } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { Banner } from '../shared/components/banner/banner';
import { type BannerType, IsolatedBannerManager } from '../services/banner';
import { SettingField } from './setting-field';
import type { ApplicationSettingChangeInput, PreviewApplicationSettingsMutation } from '../../../graphql/generated';
import { SettingsPreview } from './settings-preview';
import { amend, Draft, draftIssues, matches } from './settings-draft';
import { SettingEntry, settingGroups } from './settings-catalog';
import { SettingsData } from './settings-data';

type Review = PreviewApplicationSettingsMutation['previewApplicationSettings'];

@Component({
  selector: 'app-settings',
  templateUrl: './settings.html',
  imports: [Banner, RouterLink, TranslatePipe, SettingField, SettingsPreview],
  providers: [SettingsData],
})
export class Settings {
  protected readonly store = inject(SettingsData);
  private readonly destroy = inject(DestroyRef);
  private readonly translate = inject(TranslateService);
  protected readonly draft = linkedSignal({ source: this.store.accessKey, computation: (): Draft => new Map() });
  protected readonly preview = linkedSignal({ source: this.store.accessKey, computation: (): Review | null => null });
  protected readonly busy = linkedSignal({ source: this.store.accessKey, computation: () => false });
  protected readonly notices = linkedSignal({
    source: this.store.accessKey, computation: () => new IsolatedBannerManager(),
  });
  protected readonly reconcile = linkedSignal({ source: this.store.accessKey, computation: () => false });
  private readonly reviewButton = viewChild<ElementRef<HTMLButtonElement>>('reviewButton');
  protected readonly issues = computed(() => {
    const data = this.store.data();
    return draftIssues(data?.entries ?? [], this.draft(), data?.requiredLanguage ?? '');
  });
  protected readonly warnings = computed(() => [...new Set(this.issues().values())]);
  protected readonly editable = computed(() => this.store.canEdit() && !this.busy() && !this.reconcile());

  constructor() {
    const session = this.store.session;
    if (!session) return;
    this.destroy.onDestroy(session.onSuspend(() => {
      if (!this.busy()) return;
      this.busy.set(false);
      // An interrupted review needs another explicit click. An interrupted Apply
      // may have committed. Compare against a fresh read before accepting a retry.
      if (this.preview()) {
        this.preview.set(null);
        this.reconcile.set(true);
        this.store.refresh();
      }
    }));
  }

  protected edit(entry: SettingEntry, action: ApplicationSettingChangeInput | null) {
    if (this.store.session?.locked() || !this.editable()) return;
    this.preview.set(null);
    this.notices().clear();
    this.draft.update(draft => amend(draft, entry, action));
  }

  protected discard() {
    if (this.store.session?.locked()) return;
    this.preview.set(null);
    this.draft.set(new Map());
    this.notices().clear();
    this.reconcile.set(false);
  }

  protected cancel() {
    if (this.store.session?.locked() || this.busy()) return;
    this.preview.set(null);
    this.reviewButton()?.nativeElement.focus();
  }

  protected reload() {
    if (this.store.session?.locked() || this.busy()) return;
    this.preview.set(null);
    if (this.draft().size) {
      this.reconcile.set(true);
      this.notify('warning', 'settingsEdit.changed');
    }
    this.store.refresh();
  }

  // Never merge a stale draft automatically. Compare each proposal with the current
  // server state and require another explicit review for all outstanding changes.
  protected readonly outstanding = computed(() => {
    const data = this.store.data();
    const changes = this.draft();
    return data?.entries.filter(entry => {
      const action = entry.id && changes.get(entry.id);
      return action && !matches(entry, action);
    }) ?? [];
  });

  protected compareAgain() {
    if (this.store.session?.locked() || !this.store.canEdit() || !this.reconcile()) return;
    const pending = new Map(this.draft());
    const changes = this.outstanding();
    this.discard();
    for (const entry of changes) this.edit(entry, pending.get(entry.id!)!);
  }

  protected async review() {
    const data = this.store.data();
    const key = this.store.accessKey();
    const lifetime = this.store.session?.lifetime;
    if (this.store.session?.locked() || !this.editable() || !data || !this.draft().size || this.issues().size || this.preview()) return;
    this.busy.set(true);
    this.notices().clear();
    const response = await this.store.preview({ revision: data.revision, changes: [...this.draft().values()] });
    if (this.destroy.destroyed || lifetime?.aborted || key !== this.store.accessKey()) return;
    this.busy.set(false);
    if (!response?.confirmation || response.errorCode) {
      this.problem(response?.errorCode);
      return;
    }
    const requested = this.draft();
    if (response.changes.length !== requested.size || new Set(response.changes.map(row => row.id)).size !== requested.size ||
        response.changes.some(row => requested.get(row.id)?.operation !== row.operation)) {
      this.problem('INCOMPLETE');
      return;
    }
    this.preview.set(response);
  }

  protected async apply() {
    const key = this.store.accessKey();
    const lifetime = this.store.session?.lifetime;
    const data = this.store.data();
    const confirmation = this.preview()?.confirmation;
    if (this.store.session?.locked() || !this.editable() || !data || !confirmation) return;
    this.busy.set(true);
    const response = await this.store.apply({ revision: data.revision, changes: [...this.draft().values()], confirmation });
    if (this.destroy.destroyed || lifetime?.aborted || key !== this.store.accessKey()) return;
    this.busy.set(false);
    this.preview.set(null);
    if (response?.revision && !response.errorCode) {
      const languages = this.draft().has('ENABLED_LANGUAGES');
      this.discard();
      this.notify('success', languages ? 'settingsEdit.savedLanguages' : 'settingsEdit.saved');
      this.store.refresh();
    } else if (response?.errorCode) {
      this.problem(response.errorCode);
    } else {
      this.reload();
      this.notify('warning', 'settingsEdit.unknown');
    }
  }

  private problem(code?: string | null) {
    if (code === 'STALE' || code === 'HOSTS' || code === 'INVALID_PREVIEW' || code === 'FORBIDDEN') {
      this.reload();
      return;
    }
    if (code === 'EXPIRED') this.notify('warning', 'settingsPreview.expired');
    else if (code === 'REPORT_FORMAT_REQUIRED') this.notify('error', 'settingsFeatures.reportFormatRequired');
    else if (code === 'NO_CHANGE') this.notify('info', 'settingsEdit.noChange');
    else this.notify('error', 'settingsEdit.failed');
  }

  private notify(type: BannerType, key: string) {
    // Keep the outcome visible across the refresh, scoped to this editor and draft.
    const notices = this.notices();
    notices.clear();
    notices[type](this.translate.instant(key), '', 0);
  }

  protected readonly search = linkedSignal({ source: this.store.accessKey, computation: () => '' });
  protected readonly selected = linkedSignal({ source: this.store.accessKey, computation: () => 'exams' });
  protected readonly groups = computed(() => {
    this.translate.currentLang();
    return settingGroups(this.store.data()?.entries ?? [], this.search().trim(), key => this.translate.instant(key));
  });
  protected readonly active = computed(() => {
    const groups = this.groups();
    return groups.find(group => group.id === this.selected()) ?? groups.at(0);
  });
  protected readonly visible = computed(() => {
    const group = this.active();
    return this.search().trim() || !group ? this.groups() : [group];
  });
  protected readonly count = computed(() => this.groups().reduce((sum, group) => sum + group.entries.length, 0));
}

import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, effect, inject, linkedSignal, resource } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { ExamSessionAccess } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { Banner } from '../shared/components/banner/banner';
import { PullToRefresh } from '../shared/components/pull-to-refresh/pull-to-refresh';
import { LocalizedDate } from '../shared/pipes/localized-date';
import { ExamSessionData } from './exam-session-data';

@Component({
  imports: [NgTemplateOutlet, RouterLink, TranslatePipe, Banner, PullToRefresh, LocalizedDate],
  selector: 'app-exam-session-list',
  templateUrl: './exam-session-list.html',
})
export class ExamSessionList {
  private readonly permissions = inject(PermissionsService);
  private readonly data = inject(ExamSessionData);

  protected readonly online = this.data.online;
  protected readonly canCreate = computed(() =>
    ExamSessionAccess.create.every((grant) => this.permissions.hasPermission(grant)),
  );
  protected readonly canOpen = computed(() =>
    ExamSessionAccess.detail.every((grant) => this.permissions.hasPermission(grant)),
  );
  protected readonly access = computed(() =>
    ExamSessionAccess.directory.every((grant) => this.permissions.hasPermission(grant))
      ? this.data.accessKey()
      : '',
  );

  // Only service-issued cursors are retained. A different principal or grant set starts on page one.
  protected readonly cursors = linkedSignal({
    source: this.access,
    computation: (): string[] => [],
  });
  protected readonly directory = resource({
    params: () => {
      const access = this.access();
      return access && this.online() ? { access, after: this.cursors().at(-1) ?? null } : undefined;
    },
    loader: async ({ params }) => ({
      page: await this.data.directory(params.after),
      updated: new Date(),
    }),
  });
  protected readonly denied = computed(
    () => !this.access() || this.directory.error()?.message === 'EXAM_SESSION_DENIED',
  );

  // Only a pull starts the indicator. Any subsequent status change ends it, including cancellation.
  protected readonly isRefreshing = linkedSignal({
    source: this.directory.status,
    computation: () => false,
  });

  constructor() {
    // Keep focus on the active row during background refreshes. If an event arrives during
    // a request, wait for that request to finish and revalidate the page once more.
    let seen = this.data.invalidated();
    let wasOnline = this.online();
    effect(() => {
      const event = this.data.invalidated();
      if (wasOnline !== this.online()) {
        // The resource already reacts to reconnect via its parameters.
        wasOnline = this.online();
        seen = event;
        return;
      }
      if (event === seen || this.directory.isLoading()) return;
      seen = event;
      this.directory.reload();
    });
  }

  protected refresh(): void {
    if (!this.online() || this.denied() || this.directory.isLoading()) return;
    this.isRefreshing.set(this.directory.reload());
  }

  protected turnPage(cursor: string | null, heading: HTMLElement): void {
    if (this.directory.isLoading() || !this.online()) return;
    this.cursors.update((history) => (cursor ? [...history, cursor] : history.slice(0, -1)));
    heading.focus();
  }
}

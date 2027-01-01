import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, DestroyRef, effect, inject, linkedSignal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { PermissionsService } from '../auth/services/permissions';
import { FeatureCapabilities } from '../services/feature-capabilities';
import { Banner } from '../shared/components/banner/banner';
import { PullToRefresh } from '../shared/components/pull-to-refresh/pull-to-refresh';
import { LocalizedDate } from '../shared/pipes/localized-date';
import { ExamSessionData } from './exam-session-data';
import { SessionPaging, sessionPaging } from './exam-session-paging';

@Component({
  imports: [SessionPaging, NgTemplateOutlet, RouterLink, TranslatePipe, Banner, PullToRefresh, LocalizedDate],
  selector: 'app-exam-session-list',
  templateUrl: './exam-session-list.html',
})
export class ExamSessionList {
  private readonly router = inject(Router);
  private readonly permissions = inject(PermissionsService);
  private readonly data = inject(ExamSessionData);
  private readonly features = inject(FeatureCapabilities);

  protected readonly online = this.data.online;
  protected readonly manualUpdates = this.data.manualUpdates;
  protected readonly canCreate = computed(() =>
    ExamSessionAccess.create.every((grant) => this.permissions.hasPermission(grant))
      && this.features.has('CreateSessions')
      && (this.permissions.hasPermission(Permissions.RefTests.Approve) || this.features.has('SubmitForApproval')),
  );
  protected readonly canOpen = computed(() =>
    ExamSessionAccess.detail.every((grant) => this.permissions.hasPermission(grant)),
  );
  protected readonly access = computed(() =>
    ExamSessionAccess.directory.every((grant) => this.permissions.hasPermission(grant))
      ? this.data.accessKey()
      : '',
  );

  protected readonly paging = sessionPaging(
    computed(() => this.access() || undefined), this.online,
    (_, after) => this.data.directory(after),
  );
  protected readonly directory = this.paging.pages;
  protected readonly denied = computed(
    () => !this.access() || this.directory.error()?.message === 'EXAM_SESSION_DENIED',
  );

  // Only a pull starts the indicator. Any subsequent status change ends it, including cancellation.
  protected readonly isRefreshing = linkedSignal({
    source: this.directory.status,
    computation: () => false,
  });

  constructor() {
    if (this.data.staff) {
      inject(DestroyRef).onDestroy(this.data.staff.onRetire(() => {
        this.directory.destroy();
        this.isRefreshing.set(false);
      }));
    }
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
      if (event === seen || !this.access() || this.directory.isLoading()) return;
      seen = event;
      this.directory.reload();
    });
  }

  protected refresh(): void {
    if (this.data.staff?.locked() || !this.online() || this.denied() || this.directory.isLoading()) return;
    this.isRefreshing.set(this.directory.reload());
  }

  protected openSession(event: MouseEvent, id: string): void {
    // Let the real link handle keyboard navigation, new tabs and modifier clicks.
    if (this.data.staff?.locked() || !this.canOpen() || this.denied() || !this.online() || event.button !== 0 ||
        event.ctrlKey || event.metaKey || event.shiftKey || event.altKey ||
        (event.target instanceof Element && event.target.closest('a,button'))) return;
    void this.router.navigate(['/exam-sessions', id]);
  }
}

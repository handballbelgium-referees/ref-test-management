import { Component, DestroyRef, ElementRef, inject, signal } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { AuditLogData } from '../../audit-logs/audit-log-data';
import { RefTestDetailData } from '../../ref-tests/detail/services/ref-test-detail-data';
import { RefTestFilterActions } from '../../ref-tests/list/services/ref-test-filter-actions';
import { RefTestFilterState } from '../../ref-tests/list/services/ref-test-filter-state';
import { RefTestLocalStateManager } from '../../ref-tests/list/services/ref-test-local-state-manager';
import { RefTestQueryBuilder } from '../../ref-tests/list/services/ref-test-query-builder';
import { RefTestSelectionManager } from '../../ref-tests/list/services/ref-test-selection-manager';
import { RefTestCacheUpdater } from '../../ref-tests/services/ref-test-cache-updater';
import { RefTestCacheWriter } from '../../ref-tests/services/ref-test-cache-writer';
import { RefTestData } from '../../ref-tests/services/ref-test-data';
import { Auth } from './auth';
import { OrganizerSession } from './organizer-session';

/** Component providers die with the protected route, including pagination and last-good results. */
@Component({
  selector: 'app-organizer',
  imports: [RouterOutlet],
  template: '@if (!closed()) { <router-outlet /> }',
  providers: [
    RefTestData, RefTestFilterState, RefTestFilterActions, RefTestSelectionManager, RefTestQueryBuilder,
    RefTestLocalStateManager, RefTestDetailData, RefTestCacheUpdater, RefTestCacheWriter, AuditLogData,
  ],
  host: {
    '(document:visibilitychange)': 'visibilityChanged()',
    '(window:pagehide)': 'suspend()',
    '(window:pageshow)': 'restore($event)',
  },
})
export class OrganizerOperations {
  protected readonly closed = signal(false);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private readonly auth = inject(Auth);

  constructor() {
    const detach = inject(OrganizerSession).mount(() => {
      this.suspend();
      this.closed.set(true);
    }, () => {
      if (!this.closed() && !this.host.ownerDocument.hidden) {
        this.host.hidden = false;
        this.host.inert = false;
      }
    });
    inject(DestroyRef).onDestroy(detach);
  }

  protected suspend() {
    this.host.hidden = true;
    this.host.inert = true;
  }

  protected visibilityChanged() {
    if (this.host.ownerDocument.hidden) this.suspend();
    else if (!this.closed()) this.auth.refreshPermissions();
  }

  protected restore(event: Event) {
    if (!(event instanceof PageTransitionEvent) || !event.persisted || this.closed()) return;
    this.auth.refreshPermissions();
  }
}

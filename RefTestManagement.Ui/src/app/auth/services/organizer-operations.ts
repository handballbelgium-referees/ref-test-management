import { afterNextRender, Component, DestroyRef, ElementRef, inject, Injector, signal } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { Dialog } from '../../shared/components/dialog/dialog';
import { AuditLogData } from '../../audit-logs/audit-log-data';
import { PendingDetailEdits } from '../../ref-tests/detail/services/pending-detail-edits';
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
    PendingDetailEdits, RefTestLocalStateManager, RefTestDetailData, RefTestCacheUpdater, RefTestCacheWriter, AuditLogData,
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
  private readonly injector = inject(Injector);

  private suspended = false;
  private restoreFocus?: () => void;

  constructor() {
    const detach = inject(OrganizerSession).mount(() => {
      this.hide();
      this.restoreFocus = undefined;
      this.closed.set(true);
    });
    if (this.host.ownerDocument.hidden) this.suspend();
    inject(DestroyRef).onDestroy(() => {
      this.restoreFocus = undefined;
      detach();
      this.auth.detachOrganizer();
    });
  }

  private hide() {
    this.host.hidden = true;
    this.host.inert = true;
  }

  protected suspend() {
    if (this.closed() || this.suspended) return;
    // A second interruption can arrive before the first reveal, while focus is on body.
    this.restoreFocus ??= Dialog.captureFocus(this.host);
    this.hide();
    this.suspended = true;
    this.auth.suspendOrganizer();
  }

  protected visibilityChanged() {
    if (this.host.ownerDocument.hidden) this.suspend();
    else this.resume();
  }

  protected restore(event: Event) {
    if (event instanceof PageTransitionEvent && event.persisted) this.resume();
  }

  private resume() {
    if (this.closed() || !this.suspended || this.host.ownerDocument.hidden) return;
    // pageshow and visibilitychange can describe the same return in either order.
    this.suspended = false;
    this.auth.restoreOrganizer(() => {
      // Session.update permanently closes the view for a new subject or reduced access.
      if (this.closed() || this.suspended || this.host.ownerDocument.hidden) return;
      this.host.hidden = false;
      this.host.inert = false;
      // A background refresh can disable the old target on this very render.
      // Let the dialog choose its fallback from the newly rendered controls.
      if (this.restoreFocus) {
        afterNextRender(() => {
          if (this.closed() || this.suspended || this.host.hidden || this.host.ownerDocument.hidden) return;
          this.restoreFocus?.();
          this.restoreFocus = undefined;
        }, { injector: this.injector });
      }
    });
  }
}

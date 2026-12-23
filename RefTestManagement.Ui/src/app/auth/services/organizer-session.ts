import { PendingDetailEdits } from '../../ref-tests/detail/services/pending-detail-edits';
import { inject, Service } from '@angular/core';
import { ActivatedRouteSnapshot, Router } from '@angular/router';
import { ApolloLink, InMemoryCache } from '@apollo/client';
import { EMPTY, filter, startWith, Subject, switchMap, takeUntil } from 'rxjs';
import { Banner } from '../../services/banner';
import { RecoveryDestination } from './recovery-destination';
import { Permissions } from '../models/permissions';

export function grantsAccess(grants: string[], permission: string): boolean {
  const colon = permission.indexOf(':');
  return grants.includes(Permissions.Superadmin) || grants.includes(permission) ||
    (colon > 0 && grants.includes(permission.slice(0, colon) + ':*'));
}

// Participant and privacy operations belong to independent sessions.
const independent = new Set([
  'GetEnabledLanguages', 'GetIdentityProvider', 'GetPrivacyNotice', 'GetScoreConfiguration',
  'getResultsEmailDelayMinutes', 'GetRefTestByToken', 'CreateRefTestSession', 'AcceptPrivacyNotice',
  'StartRefTest', 'SaveRefTestProgress', 'CompleteRefTest', 'WithdrawConsent', 'RefTestSessionLock',
  'RefTestTimeExtended', 'RequestPersonalDataExport', 'ConfirmPersonalDataExport',
  'RequestPrivacyWithdrawal', 'ConfirmPrivacyWithdrawal',
]);

/** Retire a mounted view and its observers before the next identity reaches the header. */
@Service()
export class OrganizerSession {
  private readonly router = inject(Router);
  private readonly recovery = inject(RecoveryDestination);
  private readonly banner = inject(Banner);
  private readonly edits = inject(PendingDetailEdits);
  private readonly retired = new Subject<void>();
  private readonly suspension = new Subject<boolean>();
  // A retired view must never receive a later owner's resume event.
  readonly suspensionChanges = this.suspension.pipe(takeUntil(this.retired));
  private paused = false;
  private identity?: string;
  // Session subjects come from the API's configured identity provider. This value never
  // crosses a page reload or provider change and carries no profile or draft fields.
  private interruptedOwner?: string;
  private grants: string[] = [];
  private cache?: InMemoryCache;
  private close?: () => void;

  get mounted(): boolean {
    return !!this.close;
  }

  mount(close: () => void) {
    this.close = close;
    if (!this.identity) close();
    return () => {
      if (this.close === close) {
        this.close = undefined;
      }
    };
  }

  pause() {
    if (!this.identity || this.paused) return;
    this.paused = true;
    this.suspension.next(true);
  }

  link(cache: InMemoryCache) {
    this.cache = cache;
    return new ApolloLink((op, next) => {
      if (independent.has(op.operationName ?? '')) return next(op);
      if (!this.identity) return EMPTY;
      if (op.operationType === 'subscription') {
        // Keep the watch alive, but dispose its current transport including SSE retries.
        op.setContext({ organizerStream: true });
        return this.suspension.pipe(
          startWith(this.paused),
          switchMap(paused => paused ? EMPTY : next(op)),
          takeUntil(this.retired),
        );
      }
      // Never queue a write for resume. Cancellation also detaches pending keys and retries.
      if (this.paused) return EMPTY;
      return next(op).pipe(takeUntil(this.suspension.pipe(filter(Boolean))), takeUntil(this.retired));
    });
  }

  discardView() {
    this.retired.next();
    this.banner.clear();
    // Evict without refetching old watches or resetting an unrelated participant session.
    const cache = this.cache;
    if (cache) {
      for (const fieldName of ['refTests', 'refTest', 'refTestTitles', 'auditLogs',
        'questionsByNumber', 'searchQuestionsByNumber']) {
        cache.evict({ fieldName, broadcast: false });
      }
      // Explicit fragment writes can retain normalized records independently of ROOT_QUERY.
      for (const id of Object.keys(cache.extract())) {
        if (/^(RefTest|RefTestTitle|AuditLogDto):/.test(id)) cache.evict({ id, broadcast: false });
      }
      cache.gc();
    }
  }

  update(subject?: string, grants: string[] = [], transient = false) {
    const changed = this.identity && this.identity !== subject;
    const reduced = this.grants.some(grant => !grantsAccess(grants, grant));
    const allowed = this.router.routerState.snapshot.root.children.every(function allowedChild(
      route: ActivatedRouteSnapshot,
    ): boolean {
      const permission = route.data['permission'];
      return (!permission || grantsAccess(grants, permission)) && route.children.every(allowedChild);
    });
    const retire = changed || reduced || (this.close && !allowed);
    if (transient && !subject) {
      this.interruptedOwner ??= this.identity;
      if (this.interruptedOwner) this.edits.suspend();
    } else {
      const returning = this.interruptedOwner !== undefined;
      const canEdit = grantsAccess(grants, Permissions.RefTests.ViewDetail) &&
        (grantsAccess(grants, Permissions.RefTests.UpdateConfiguration) ||
          grantsAccess(grants, Permissions.RefTests.UpdateNotifications));
      if (returning && subject === this.interruptedOwner && canEdit) this.edits.resume();
      else if (returning || retire || !subject) this.edits.reset();
      this.interruptedOwner = undefined;
    }
    if (retire) {
      this.identity = undefined;
      this.close?.();
      this.discardView();

      const pending = this.router.currentNavigation()?.extractedUrl.toString();
      if (this.close || (pending && /^\/(ref-tests|audit-logs)(?:[/?#;]|$)/.test(pending))) {
        // An outage may resume only once. Auth clears the destination on subject change.
        if (transient || (!changed && subject && allowed)) this.recovery.remember(this.router.url);
        else if (subject && !allowed) this.recovery.deny();
        void this.router.navigateByUrl('/', { replaceUrl: true });
      }
    }
    this.identity = subject;
    this.grants = grants;
    if (this.paused) {
      this.paused = false;
      if (subject) this.suspension.next(false);
    }
  }
}

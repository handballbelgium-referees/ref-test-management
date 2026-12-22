import { inject, Service } from '@angular/core';
import { ActivatedRouteSnapshot, Router } from '@angular/router';
import { ApolloLink, InMemoryCache } from '@apollo/client';
import { EMPTY, Subject, takeUntil } from 'rxjs';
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
  private readonly retired = new Subject<void>();
  private identity?: string;
  private grants: string[] = [];
  private cache?: InMemoryCache;
  private close?: () => void;
  private reveal?: () => void;

  mount(close: () => void, reveal: () => void) {
    this.reveal = reveal;
    this.close = close;
    if (!this.identity) close();
    return () => {
      if (this.close === close) {
        this.close = undefined;
        this.reveal = undefined;
      }
    };
  }

  link(cache: InMemoryCache) {
    this.cache = cache;
    return new ApolloLink((op, next) => {
      if (independent.has(op.operationName ?? '')) return next(op);
      if (!this.identity) return EMPTY;
      // This link wraps retries, operation-key acquisition and SSE reconnection.
      return next(op).pipe(takeUntil(this.retired));
    });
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
    if (changed || reduced || (this.close && !allowed)) {
      this.identity = undefined;
      this.close?.();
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

      const pending = this.router.currentNavigation()?.extractedUrl.toString();
      if (this.close || (pending && /^\/(ref-tests|audit-logs)(?:[/?#;]|$)/.test(pending))) {
        // An outage may resume only once. Auth clears the destination on subject change.
        if (transient || (!changed && subject && allowed)) this.recovery.remember(this.router.url);
        else if (subject && !allowed) this.recovery.deny();
        void this.router.navigateByUrl('/', { replaceUrl: true });
      }
    } else if (subject) {
      this.reveal?.();
    }
    this.identity = subject;
    this.grants = grants;
  }
}

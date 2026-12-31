import {
  afterRenderEffect, Component, computed, DestroyRef, DOCUMENT, effect, ElementRef, inject, Injector,
  input, output, signal, viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { GetRefTestByIdQuery, ReleaseAction, SessionHeaderFragment } from '../../../../../../graphql/generated';
import { Permissions } from '../../../../auth/models/permissions';
import { Auth } from '../../../../auth/services/auth';
import { PermissionsService } from '../../../../auth/services/permissions';
import { Banner } from '../../../../services/banner';
import { Dialog } from '../../../../shared/components/dialog/dialog';
import { formatScheduleTime } from '../../../../shared/components/exam-schedule/schedule-time';
import { parseTimestamp } from '../../../../shared/utils/brussels-time';
import {
  PublicationData, publicationPageSize, PublicationPreview, PublicationScope,
} from '../../../services/publication-data';

type AttemptPublication = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>['publication'];
type Publication = AttemptPublication | SessionHeaderFragment['publication'];
interface Review {
  snapshot: Publication;
  scope: PublicationScope;
  actor: string | undefined;
  offset: number;
  page?: PublicationPreview;
  requestId?: string;
}

@Component({
  imports: [Dialog, TranslatePipe],
  selector: 'app-publication-panel',
  templateUrl: './publication-panel.html',
  host: { class: 'block min-w-0' },
})
export class PublicationPanel {
  private readonly permissions = inject(PermissionsService);
  private readonly translate = inject(TranslateService);
  private readonly banner = inject(Banner);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly data = inject(PublicationData);
  private readonly actor = computed(() => this.injector.get(Auth).user()?.sub);
  private readonly notice = viewChild<ElementRef<HTMLElement>>('notice');

  readonly targetId = input.required<string>();
  readonly publication = input<Publication>();
  readonly refreshRequested = output<void>();

  protected readonly session = computed(() => {
    const value = this.publication();
    return value && 'completedCount' in value ? value : null;
  });
  protected readonly attempt = computed(() => {
    const value = this.publication();
    return value && 'scoreBlock' in value ? value : null;
  });
  protected readonly pageSize = publicationPageSize;
  protected readonly review = signal<Review | null>(null);
  protected readonly busy = signal(false);
  protected readonly retry = signal(false);

  protected readonly actions = computed(() => {
    const session = this.session();
    const test = this.attempt();
    const actions: ReleaseAction[] = [];
    if ((!session && !test) || test?.examSessionId || !this.allowed(false)) return actions;

    const pendingScore = session
      ? session.scoresPublished < session.completedCount && session.policy.score === 'MANUAL'
      : test?.scoreBlock === 'AWAITING_STAFF';
    const answers = this.allowed(true);
    const implicit = !!session?.closedAtUtc && session.policy.review === 'SESSION_CLOSE';
    if (pendingScore && (!implicit || answers)) actions.push('SCORE');

    if (!answers || (session && !session.closedAtUtc)) return actions;
    // A migrated sitting can still contain manual reviews alongside new automatic ones.
    if (session && session.policy.review !== 'MANUAL' && session.policy.origin !== 'UPGRADE') return actions;
    if (session ? session.scoresPublished > session.reviewsPublished : test?.reviewBlock === 'AWAITING_STAFF') {
      actions.push('REVIEW');
    }
    if (pendingScore && (session ?? test)?.policy.review === 'MANUAL') actions.push('BOTH');
    return actions;
  });

  constructor() {
    const body = inject(DOCUMENT).body;
    const open = computed(() => !!this.review());
    // Paging replaces or disables the focused control. Keep keyboard focus inside the dialog.
    afterRenderEffect(() => {
      if (this.review()) this.notice()?.nativeElement.focus();
    });
    effect(onCleanup => {
      if (!open()) return;
      const overflow = body.style.overflow;
      body.style.overflow = 'hidden';
      onCleanup(() => { body.style.overflow = overflow; });
    });
    effect(onCleanup => {
      const current = this.review();
      if (!current) return;
      if (current.scope.id !== this.targetId() || current.scope.session !== !!this.session()) {
        this.close();
      } else if (!this.authorized(current)) {
        this.fail('denied');
      } else if (!current.requestId && (current.snapshot !== this.publication() ||
          !this.actions().includes(current.scope.action))) {
        this.fail('stale');
      } else if (!this.busy() && current.page && !current.requestId) {
        const remaining = parseTimestamp(current.page.expiresAtUtc) - Date.now();
        const timer = setTimeout(() => this.fail('stale'), remaining);
        onCleanup(() => clearTimeout(timer));
      }
    });
  }

  protected time(instant: string): string {
    return formatScheduleTime(instant, this.translate.currentLang() ?? 'en');
  }

  protected pending(group: NonNullable<SessionHeaderFragment['publication']>, score: boolean): string | null {
    if ((score ? group.scoresPublished : group.reviewsPublished) === group.completedCount) return null;
    if (!score && group.scoresPublished === group.reviewsPublished) return 'AWAITING_SCORE';
    const mode = score ? group.policy.score : group.policy.review;
    if (!group.closedAtUtc && (!score || mode === 'SESSION_CLOSE')) return 'AWAITING_CLOSE';
    if (mode === 'MANUAL' || (!score && group.policy.origin === 'UPGRADE')) return 'AWAITING_STAFF';
    return 'AWAITING_PROCESSING';
  }

  protected preview(action: ReleaseAction): void {
    if (this.review() || !this.actions().includes(action)) return;
    this.load({
      snapshot: this.publication(),
      scope: { id: this.targetId(), session: !!this.session(), action },
      actor: this.actor(), offset: 0,
    });
  }

  protected move(offset: number): void {
    const current = this.review();
    if (!current?.page || this.busy() || current.requestId) return;
    this.load({ ...current, offset });
  }

  private load(current: Review): void {
    if (!this.authorized(current)) return this.fail('denied');
    this.review.set(current);
    this.busy.set(true);
    this.data.preview(current.scope, current.offset, current.page?.fingerprint)
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: page => {
          if (current !== this.review()) return;
          const updated = { ...current, page };
          if (!this.authorized(updated)) return this.fail('denied');
          if (!(parseTimestamp(page.expiresAtUtc) > Date.now())) return this.fail('stale');
          this.busy.set(false);
          this.review.set(updated);
        },
        error: (error: Error) => {
          if (current === this.review()) this.fail(error.message);
        },
      });
  }

  protected confirm(): void {
    const current = this.review();
    if (this.busy() || !current?.page?.eligible) return;
    if (!this.authorized(current)) return this.fail('denied');
    // A lost response can be replayed after expiry. Only the server can recover the receipt.
    if (!current.requestId && (current.snapshot !== this.publication() ||
        !(parseTimestamp(current.page.expiresAtUtc) > Date.now()))) {
      return this.fail('stale');
    }
    const submitted = { ...current, requestId: current.requestId ?? crypto.randomUUID() };
    this.review.set(submitted);
    this.retry.set(false);
    this.busy.set(true);
    this.data.publish(current.scope, current.page.fingerprint, submitted.requestId)
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: receipt => {
          if (submitted !== this.review()) return;
          if (!this.authorized(submitted)) return this.fail('denied');
          this.close();
          const message = this.translate.instant('publicationPanel.published', receipt);
          if (receipt.refreshFailed) {
            this.banner.warning(message, this.translate.instant('publicationPanel.refreshFailed'));
          } else {
            this.banner.success(message);
          }
          this.refreshRequested.emit();
        },
        error: (error: Error) => {
          if (submitted !== this.review()) return;
          if (error.message !== 'failed') return this.fail(error.message);
          this.busy.set(false);
          this.retry.set(true);
        },
      });
  }

  protected cancel(): void {
    if (this.busy() && this.review()?.requestId) return;
    const uncertain = this.retry();
    this.close();
    if (uncertain) this.refreshRequested.emit();
  }

  private allowed(answers: boolean): boolean {
    const grants = Permissions.RefTests;
    const has = (grant: string) => this.permissions.hasPermission(grant);
    return has(grants.PublishResults) && has(grants.ViewDetail) &&
      (!this.session() || (has(grants.ViewList) && has(grants.ViewExamSession))) &&
      (!answers || has(grants.ViewDetailQuestions));
  }

  private authorized({ actor, scope, page }: Review): boolean {
    return !!actor && actor === this.actor() && scope.id === this.targetId() && scope.session === !!this.session() &&
      this.allowed(scope.action !== 'SCORE' || !!page?.reviews || !!page?.implicitReview);
  }

  private close(): void {
    this.review.set(null);
    this.busy.set(false);
    this.retry.set(false);
  }

  private fail(code: string): void {
    this.close();
    if (code === 'denied') this.permissions.refresh();
    this.banner.error(this.translate.instant('publicationPanel.' + code));
    if (code !== 'failed') this.refreshRequested.emit();
  }
}

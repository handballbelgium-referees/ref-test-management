import {
  afterNextRender, Component, computed, DestroyRef, DOCUMENT, effect, ElementRef, inject, Injector, input, output,
  signal, untracked, viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import { EMPTY, fromEvent, map, merge } from 'rxjs';
import { IsolatedBannerManager } from '../../../services/banner';
import { Banner } from '../../../shared/components/banner/banner';
import {
  ConfigurationAccess, ExamConfiguration, projectExamConfiguration, resolveConfigurationChoices,
} from '../exam-configuration-draft';
import { TemplateData, TemplateError, TemplateItem, TemplatePage, type TemplatePreview as SavedTemplate } from './template-data';
import { TemplateEditor } from './template-editor';
import { TemplatePreview } from './template-preview';

const messages = {
  TEMPLATE_CONFLICT: 'templates.conflict',
  TEMPLATE_NOT_FOUND: 'templates.conflict',
  TEMPLATE_NAME_TAKEN: 'templates.duplicate',
  TEMPLATE_FORBIDDEN: 'templates.denied',
  TEMPLATE_INVALID: 'templates.invalid',
  TEMPLATE_UNREADABLE: 'templates.unreadable',
  FEATURE_DISABLED: 'templates.disabled',
  SETTINGS_UNAVAILABLE: 'creationDefaults.unavailable',
  CREATION_DEFAULTS_STALE: 'creationDefaults.changed',
  REFTEST_PUBLICATION_INVALID: 'templates.incompatible',
  REFTEST_QUESTIONS_INVALID: 'templates.questions',
  REFTEST_QUESTIONS_MISSING: 'templates.missing',
  REFTEST_QUESTIONS_UNAVAILABLE: 'templates.lookupFailed',
  TEMPLATE_UNAVAILABLE: 'templates.loadFailed',
  TEMPLATE_UNCONFIRMED: 'templates.unconfirmed',
} as const;

@Component({
  selector: 'app-template-library',
  templateUrl: './template-library.html',
  imports: [TranslatePipe, Banner, TemplatePreview, TemplateEditor],
  providers: [TemplateData],
})
export class TemplateLibrary {
  readonly inSession = input.required<boolean>();
  readonly configuration = input.required<ExamConfiguration | null>();
  readonly marker = input.required<string>();
  readonly participants = input(0);
  readonly draftRevision = input<() => number>(() => 0);
  readonly access = input<ConfigurationAccess | null>(null);
  readonly applied = output<{ source: SavedTemplate; revision: number; resets: string[] }>();
  readonly closed = output<void>();
  readonly refreshDefaults = output<void>();

  private readonly data = inject(TemplateData);
  private readonly translate = inject(TranslateService);
  private readonly injector = inject(Injector);
  private readonly dialog = viewChild<ElementRef<HTMLDialogElement>>('dialog');
  private readonly view = inject(DOCUMENT).defaultView;
  private readonly identity = this.data.accessKey();
  private destination?: boolean;
  private ended = false;
  private term = '';
  private pendingRename?: { id: string; name: string };
  private readonly pageSize = 10;
  private readonly reviewedMarker = signal('');
  protected readonly online = toSignal(this.view
    ? merge(fromEvent(this.view, 'online'), fromEvent(this.view, 'offline')).pipe(map(() => this.view!.navigator.onLine))
    : EMPTY, { initialValue: this.view?.navigator.onLine ?? true });
  protected readonly notices = new IsolatedBannerManager();
  protected readonly editable = computed(() => this.data.canEdit(this.inSession()));
  protected readonly search = signal('');
  protected readonly offset = signal(0);
  protected readonly page = signal<TemplatePage | null>(null);
  protected readonly preview = signal<SavedTemplate | null>(null);
  private inspected?: { revision: number; marker: string; access: string; participants: number };
  protected readonly resets = signal<string[]>([]);
  protected readonly projection = computed(() => {
    const source = this.preview();
    const access = this.access();
    return source && access ? projectExamConfiguration(source, source.defaults, this.inSession(), access) : null;
  });
  protected readonly choices = computed(() => {
    const problems = this.projection()?.problems.filter(problem => problem.code !== 'REFTEST_QUESTIONS_MISSING') ?? [];
    return [...new Map(problems.map(problem => [problem.field, problem])).values()];
  });
  protected readonly canApply = computed(() => {
    const projected = this.projection();
    const source = this.preview();
    return !this.draft() && !this.busy() && this.online() && !this.conflict() && !!source && !!projected &&
      !!resolveConfigurationChoices(projected, this.resets(), source.defaults, this.inSession());
  });
  protected readonly retirement = signal<TemplateItem | null>(null);
  protected readonly draft = signal<ExamConfiguration | null>(null);
  protected readonly name = signal('');
  protected readonly acknowledged = signal(false);
  protected readonly conflict = signal(false);
  protected readonly staleDefaults = signal(false);
  protected readonly loading = signal(false);
  protected readonly saving = signal(false);
  protected readonly busy = computed(() => this.loading() || this.saving());
  protected readonly canSave = computed(() => !this.busy() && this.online() && this.editable() &&
    !!this.draft() && this.draft() === this.configuration() && this.reviewedMarker() === this.marker() &&
    !this.staleDefaults() && !this.conflict() && (!this.incompatible() || this.acknowledged()) &&
    !!this.name().trim() && this.name().trim().length <= 100);
  protected readonly restricted = computed(() => (this.projection() ?? this.preview())?.problems.some(problem =>
    problem.code === 'TEMPLATE_FORBIDDEN' || problem.code === 'FEATURE_DISABLED'));
  protected readonly missing = computed(() => {
    const source = this.access() ? this.projection() : this.preview();
    return source?.problems.filter(problem => problem.code === 'REFTEST_QUESTIONS_MISSING')
      .map(problem => problem.position == null ? '' : source.specificQuestionNumbers?.[problem.position])
      .filter(Boolean).join(', ');
  });
  protected readonly incompatible = computed(() =>
    (this.projection() ?? this.preview())?.problems.some(problem => problem.code === 'REFTEST_PUBLICATION_INVALID'));

  constructor() {
    effect(() => {
      if (!this.authorized()) untracked(() => this.close(true));
    });
    afterNextRender(() => {
      if (this.ended || !this.authorized()) return;
      this.destination = this.inSession();
      this.dialog()?.nativeElement.showModal?.();
      this.focus('#template-search');
      void this.load();
    });
    inject(DestroyRef).onDestroy(() => this.clear());
  }

  private authorized(): boolean {
    return !!this.identity && this.identity === this.data.accessKey() && this.data.canView(this.inSession()) &&
      (this.destination === undefined || this.destination === this.inSession());
  }

  private ready(): boolean {
    return !this.ended && this.authorized() && this.online() && !this.busy();
  }

  private focus(selector = '#template-library-title'): void {
    afterNextRender(() => {
      if (this.ended) return;
      const dialog = this.dialog()?.nativeElement;
      const region = dialog?.querySelector<HTMLElement>('[role=region]');
      if (region) region.scrollTop = 0;
      dialog?.querySelector<HTMLElement>(selector)?.focus();
    }, { injector: this.injector });
  }

  private clear(): void {
    this.ended = true;
    this.data.close();
    this.notices.clear();
    this.page.set(null);
    this.reset();
    this.search.set('');
    this.pendingRename = undefined;
    this.term = '';
  }

  protected close(force = false): void {
    if (this.ended || (!force && this.saving())) return;
    this.clear();
    this.dialog()?.nativeElement.close?.();
    this.closed.emit();
  }

  protected escape(event: Event): void {
    event.preventDefault();
    this.close();
  }

  private reset(): void {
    this.inspected = undefined;
    this.resets.set([]);
    this.acknowledged.set(false);
    this.preview.set(null);
    this.retirement.set(null);
    this.draft.set(null);
    this.reviewedMarker.set('');
    this.staleDefaults.set(false);
    this.name.set('');
    this.conflict.set(false);
  }

  protected cancel(): void {
    if (this.busy()) return;
    this.reset();
    this.notices.clear();
    this.focus('#template-search');
  }

  protected reload(): void {
    const source = this.preview();
    if (source && this.draft()) this.pendingRename = { id: source.id, name: this.name() };
    void this.load(0, '');
    this.focus('#template-search');
  }

  protected async load(offset = 0, search = this.search().trim(), notice?: string): Promise<void> {
    if (!this.ready() || offset < 0) return;
    this.reset();
    this.loading.set(true);
    this.notices.clear();
    this.page.set(null);
    this.term = search;
    this.search.set(search);
    this.offset.set(offset);
    if (notice === 'templates.unconfirmed') this.notices.warning(this.translate.instant(notice), '', 0);
    else if (notice) this.notices.success(this.translate.instant(notice));
    try {
      const page = await this.data.list(this.inSession(), search, offset, this.pageSize);
      if (page && !this.ended && this.authorized()) this.page.set(page);
    } catch (error) {
      this.report(error);
    } finally {
      this.loading.set(false);
    }
  }

  protected move(direction: number): void {
    if (direction > 0 && !this.page()?.hasMore) return;
    void this.load(this.offset() + direction * this.pageSize, this.term);
    this.focus();
  }

  protected async inspect(item: TemplateItem): Promise<void> {
    if (!this.ready() || !this.page()?.items.includes(item)) return;
    const context = {
      revision: this.draftRevision()(), marker: this.marker(), access: JSON.stringify(this.access()),
      participants: this.participants(),
    };
    this.notices.clear();
    this.loading.set(true);
    try {
      const preview = await this.data.preview(this.inSession(), item);
      if (!preview || this.ended || !this.authorized()) return;
      this.inspected = context;
      if (this.access() && !this.matchesReview(preview)) {
        this.stale(preview);
        return;
      }
      this.conflict.set(false);
      this.resets.set([]);
      this.acknowledged.set(false);
      this.preview.set(preview);
      this.focus();
    } catch (error) {
      this.report(error);
    } finally {
      this.loading.set(false);
    }
  }

  private matchesReview(source: SavedTemplate): boolean {
    const context = this.inspected;
    return !!context && context.revision === this.draftRevision()() && context.marker === this.marker() &&
      context.marker === source.defaults.marker && context.participants === this.participants() &&
      context.access === JSON.stringify(this.access());
  }

  private stale(source: SavedTemplate): void {
    this.reset();
    this.conflict.set(true);
    this.notices.warning(this.translate.instant('templates.apply.stale'), '', 0);
    if (source.defaults.marker !== this.marker()) this.refreshDefaults.emit();
    this.focus();
  }

  protected choose(field: string, checked: boolean): void {
    if (!this.ready() || !this.choices().some(problem => problem.field === field)) return;
    this.resets.update(fields => checked ? [...new Set([...fields, field])] : fields.filter(key => key !== field));
  }

  protected async apply(): Promise<void> {
    const source = this.preview();
    const review = this.inspected;
    if (!this.ready() || !this.canApply() || !source || !review) return;
    if (!this.matchesReview(source)) {
      this.stale(source);
      return;
    }
    const resets = [...this.resets()];
    this.loading.set(true);
    this.notices.clear();
    try {
      // Re-read the same version. A missing number or default can change without a template edit.
      const fresh = await this.data.preview(this.inSession(), source);
      if (!fresh || this.ended || !this.authorized() || !this.online() || this.preview() !== source) return;
      const access = this.access();
      const draft = access && projectExamConfiguration(fresh, fresh.defaults, this.inSession(), access);
      if (!this.matchesReview(fresh) || JSON.stringify(source) !== JSON.stringify(fresh) || !draft ||
        !resolveConfigurationChoices(draft, resets, fresh.defaults, this.inSession())) {
        this.stale(fresh);
        return;
      }
      this.inspected = undefined;
      this.applied.emit({ source: fresh, revision: review.revision, resets });
    } catch (error) {
      this.report(error);
    } finally {
      this.loading.set(false);
    }
  }

  protected edit(copy = false): void {
    const current = this.configuration();
    if (!this.ready() || !this.editable() || !current || !this.marker() || this.restricted() ||
      (this.access() && this.preview() && !this.projection())) return;
    const source = this.preview();
    if (copy) this.preview.set(null);
    else this.name.set(source && this.pendingRename?.id === source.id ? this.pendingRename.name : source?.name ?? '');
    this.acknowledged.set(false);
    this.pendingRename = undefined;
    this.draft.set(current);
    this.reviewedMarker.set(this.marker());
    this.conflict.set(false);
    this.notices.clear();
    this.focus('#template-name');
  }

  protected reviewDefaults(): void {
    if (!this.staleDefaults() || !this.ready() || !this.editable()) return;
    const refreshed = this.configuration();
    if (!refreshed || !this.marker() || this.marker() === this.reviewedMarker()) {
      this.refreshDefaults.emit();
      return;
    }
    this.acknowledged.set(false);
    this.draft.set(refreshed);
    this.reviewedMarker.set(this.marker());
    this.staleDefaults.set(false);
    this.notices.clear();
    this.focus();
  }

  protected retire(item: TemplateItem): void {
    if (!this.ready() || !this.editable() || !this.page()?.items.includes(item)) return;
    this.notices.clear();
    this.retirement.set(item);
    this.focus();
  }

  protected async confirm(): Promise<void> {
    if (!this.ready() || !this.editable() || this.conflict()) return;
    const removal = this.retirement();
    const source = this.preview();
    const configuration = this.draft();
    if (!removal && (!configuration || !this.canSave())) return;
    this.saving.set(true);
    this.notices.clear();
    const inSession = this.inSession();
    const name = this.name().trim();
    let notice: string;
    try {
      const receipt = removal
        ? await this.data.retire({ inSession, id: removal.id, expectedVersion: removal.version })
        : await this.save(inSession, name, configuration!, source);
      if (!receipt || this.ended || !this.authorized()) return;
      notice = removal ? 'templates.retired' : 'templates.saved';
    } catch (error) {
      if (this.ended || !this.authorized()) return;
      if (error instanceof TemplateError && error.code !== 'TEMPLATE_UNCONFIRMED') {
        this.report(error);
        return;
      }
      // Never replay an ambiguous write. Show an authoritative directory before another explicit action.
      notice = 'templates.unconfirmed';
    } finally {
      this.saving.set(false);
    }
    this.reset();
    this.page.set(null);
    if (this.online()) await this.load(0, removal ? '' : name, notice);
    else this.notices.warning(this.translate.instant(notice), '', 0);
    this.focus();
  }

  private save(inSession: boolean, name: string, configuration: ExamConfiguration, source: SavedTemplate | null) {
    const input = { inSession, name, expectedCreationMarker: this.reviewedMarker(), configuration };
    return source ? this.data.update({ ...input, id: source.id, expectedVersion: source.version }) :
      this.data.create(input);
  }

  private report(error: unknown): void {
    if (this.ended || !this.authorized()) return;
    const code = error instanceof TemplateError ? error.code : 'TEMPLATE_UNAVAILABLE';
    if (code === 'TEMPLATE_FORBIDDEN' || code === 'FEATURE_DISABLED') {
      this.reset();
      this.page.set(null);
    }
    this.conflict.set(code === 'TEMPLATE_CONFLICT' || code === 'TEMPLATE_NOT_FOUND');
    if (code === 'CREATION_DEFAULTS_STALE' && this.draft()) {
      this.staleDefaults.set(true);
      this.refreshDefaults.emit();
    }
    this.notices.error(this.translate.instant(messages[code]), '', 0);
    this.focus();
  }
}

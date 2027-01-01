import { computed, DestroyRef, inject, Injectable, linkedSignal, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { filter, firstValueFrom, Observable, Subject, takeUntil } from 'rxjs';
import {
  CreateRefTestTemplateGQL, CreateRefTestTemplateInput, CreateRefTestTemplateMutation,
  GetRefTestTemplatesGQL, GetRefTestTemplatesQuery, PreviewRefTestTemplateGQL, PreviewRefTestTemplateQuery,
  RetireRefTestTemplateGQL, RetireRefTestTemplateInput, UpdateRefTestTemplateGQL, UpdateRefTestTemplateInput,
} from '../../../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../../../auth/models/permissions';
import { Auth } from '../../../auth/services/auth';
import { PermissionsService } from '../../../auth/services/permissions';
import { featureActions, FeatureAction, FeatureCapabilities } from '../../../services/feature-capabilities';

/**
 * Keep the mounted creator and library stable while the shell is locked. The
 * retained flags are only for presentation. Commands require current access.
 */
export function draftFeatures(viewer: () => string | undefined, session?: Auth['session']) {
  const capabilities = inject(FeatureCapabilities);
  const checking = computed(() => !!session?.locked() || (capabilities.status?.() ?? 'ready') !== 'ready');
  const actions = linkedSignal<{ owner?: string; checking: boolean }, ReadonlySet<FeatureAction>>({
    source: () => ({ owner: viewer(), checking: checking() }),
    computation: ({ owner, checking }, previous) => {
      if (!owner) return new Set();
      if (checking) return previous?.source.owner === owner ? previous.value : new Set();
      return new Set(featureActions.filter(action => capabilities.has(action)));
    },
    equal: (a, b) => a.size === b.size && [...a].every(action => b.has(action)),
  });
  return { checking, has: (action: FeatureAction) => actions().has(action) };
}

export type TemplatePage = GetRefTestTemplatesQuery['refTestTemplates'];
export type TemplateItem = TemplatePage['items'][number];
export type TemplatePreview = PreviewRefTestTemplateQuery['previewRefTestTemplate'];
export type TemplateReceipt = Pick<TemplateItem, 'id' | 'version'>;
type WriteResult = CreateRefTestTemplateMutation['createRefTestTemplate'];
type Response<T> = { data?: T | null; error?: unknown; loading?: boolean };
function requestOptions(templateSignal: AbortSignal) {
  return { fetchPolicy: 'no-cache', errorPolicy: 'none', context: { queryDeduplication: false, templateSignal } } as const;
}

const refusals = [
  'TEMPLATE_CONFLICT', 'TEMPLATE_NOT_FOUND', 'TEMPLATE_NAME_TAKEN', 'TEMPLATE_FORBIDDEN',
  'TEMPLATE_INVALID', 'TEMPLATE_UNREADABLE', 'FEATURE_DISABLED', 'SETTINGS_UNAVAILABLE',
  'CREATION_DEFAULTS_STALE', 'REFTEST_PUBLICATION_INVALID', 'REFTEST_QUESTIONS_INVALID',
  'REFTEST_QUESTIONS_MISSING', 'REFTEST_QUESTIONS_UNAVAILABLE',
] as const;
export type TemplateErrorCode = typeof refusals[number] | 'TEMPLATE_UNAVAILABLE' | 'TEMPLATE_UNCONFIRMED';

export class TemplateError extends Error {
  constructor(readonly code: TemplateErrorCode, readonly problems: WriteResult['problems'] = []) {
    super(code);
  }
}

// Never retain a server message, original exception, request variables or partial result.
function failure(error: unknown, writing: boolean): TemplateError {
  if (error instanceof TemplateError) return error;
  if (CombinedGraphQLErrors.is(error)) {
    const codes = error.errors.map(e => e.extensions?.['code']);
    if (codes.some(code => typeof code === 'string' && code.startsWith('AUTH_')))
      return new TemplateError('TEMPLATE_FORBIDDEN');
    const known = refusals.find(code => codes.includes(code));
    if (known) return new TemplateError(known);
  }
  if (error && typeof error === 'object' && 'status' in error && (error.status === 401 || error.status === 403))
    return new TemplateError('TEMPLATE_FORBIDDEN');
  return new TemplateError(writing ? 'TEMPLATE_UNCONFIRMED' : 'TEMPLATE_UNAVAILABLE');
}

function receipt(payload: WriteResult, id?: string): TemplateReceipt {
  const code = refusals.find(value => value === payload.errorCode);
  if (code) throw new TemplateError(code, payload.problems);
  if (payload.errorCode !== null || !payload.id || (id && payload.id !== id) || !payload.version)
    throw new TemplateError('TEMPLATE_UNCONFIRMED');
  return { id: payload.id, version: payload.version };
}

const relevant: readonly FeatureAction[] = [
  'Templates', 'CreateStandalone', 'CreateSessions', 'SubmitForApproval', 'ChooseQuestions',
  'LookupQuestions', 'IndividualDraw', 'CustomWindows', 'CustomScoring', 'CustomPublication',
  'NewAutoInvitations', 'NewAutoResults',
];
const templateGrants = [
  ...ExamSessionAccess.create, Permissions.RefTests.Approve,
  Permissions.RefTests.ConfigureScoring, Permissions.RefTests.ConfigurePublication,
  Permissions.Questions.View, Permissions.Templates.Edit,
];

/** Provided by the creator. Only explicit actions fetch data. A superseded response resolves to null. */
@Injectable()
export class TemplateData {
  private readonly auth = inject(Auth);
  private readonly permissions = inject(PermissionsService);
  private readonly features = draftFeatures(() => this.retired() ? undefined : this.auth.user()?.sub, this.auth.session);
  private readonly destroyRef = inject(DestroyRef);
  private readonly directory = inject(GetRefTestTemplatesGQL);
  private readonly inspect = inject(PreviewRefTestTemplateGQL);
  private readonly add = inject(CreateRefTestTemplateGQL);
  private readonly replace = inject(UpdateRefTestTemplateGQL);
  private readonly remove = inject(RetireRefTestTemplateGQL);
  private readonly writing = signal(false);
  private readonly retired = signal(false);
  readonly saving = this.writing.asReadonly();

  // Refreshes with unchanged grants and capabilities must not interrupt a review.
  readonly accessKey = computed(() => {
    const subject = this.auth.user()?.sub;
    if (this.retired() || this.auth.authenticationState().status !== 'authenticated' || !subject ||
        !this.permissions.hasPermission(Permissions.Templates.View) || !this.features.has('Templates')) return null;
    return JSON.stringify([subject, templateGrants.filter(key => this.permissions.hasPermission(key)),
      relevant.filter(key => this.features.has(key))]);
  });
  private readonly changes = toObservable(this.accessKey);
  private readonly cancel = new Subject<void>();
  private sequence = 0;

  constructor() {
    const session = this.auth.session;
    if (!session) return;
    this.destroyRef.onDestroy(session.onSuspend(() => {
      // Keep the initiating editor until an interrupted write is classified.
      // Closing it here would silently leave a dispatched save ready to repeat.
      if (this.saving()) this.cancel.next();
      else this.close();
    }));
    this.destroyRef.onDestroy(session.onRetire(() => {
      this.retired.set(true);
      this.close();
    }));
  }

  canView(inSession: boolean): boolean {
    const required = inSession ? ExamSessionAccess.create : [Permissions.RefTests.Create];
    return !!this.accessKey() && required.every(key => this.permissions.hasPermission(key)) &&
      this.features.has(inSession ? 'CreateSessions' : 'CreateStandalone') &&
      (this.permissions.hasPermission(Permissions.RefTests.Approve) || this.features.has('SubmitForApproval'));
  }

  canEdit(inSession: boolean): boolean {
    return this.canView(inSession) && this.permissions.hasPermission(Permissions.Templates.Edit);
  }

  list(inSession: boolean, search = '', offset = 0, limit = 20): Promise<TemplatePage | null> {
    const variables = { inSession, search, offset, limit };
    return this.request(inSession, false, options => this.directory.fetch({ ...options, variables }),
      data => data.refTestTemplates);
  }

  preview(inSession: boolean, selection: TemplateReceipt): Promise<TemplatePreview | null> {
    const variables = { inSession, id: selection.id, expectedVersion: selection.version };
    return this.request(inSession, false, options => this.inspect.fetch({ ...options, variables }), data => {
      const item = data.previewRefTestTemplate;
      if (item.id !== variables.id || item.version !== variables.expectedVersion)
        throw new TemplateError('TEMPLATE_CONFLICT');
      return item;
    });
  }

  create(input: CreateRefTestTemplateInput): Promise<TemplateReceipt | null> {
    return this.request(input.inSession, true, options => this.add.mutate({ ...options, variables: { input } }),
      data => receipt(data.createRefTestTemplate));
  }

  update(input: UpdateRefTestTemplateInput): Promise<TemplateReceipt | null> {
    return this.request(input.inSession, true, options => this.replace.mutate({ ...options, variables: { input } }),
      data => receipt(data.updateRefTestTemplate, input.id));
  }

  retire(input: RetireRefTestTemplateInput): Promise<TemplateReceipt | null> {
    return this.request(input.inSession, true, options => this.remove.mutate({ ...options, variables: { input } }),
      data => receipt(data.retireRefTestTemplate, input.id));
  }

  close(): void {
    this.sequence++;
    this.cancel.next();
    this.writing.set(false);
  }

  private async request<T, R>(inSession: boolean, writing: boolean,
    send: (options: ReturnType<typeof requestOptions>) => Observable<Response<T>>, project: (data: T) => R): Promise<R | null> {
    if (this.destroyRef.destroyed || this.saving() || this.features.checking()) return null;
    this.close();
    const sequence = this.sequence;
    const key = this.accessKey();
    if (!key || !(writing ? this.canEdit(inSession) : this.canView(inSession)))
      throw new TemplateError('TEMPLATE_FORBIDDEN');

    this.writing.set(writing);
    const transport = new AbortController();
    const session = this.auth.session;
    const lifetime = session?.lifetime;
    const current = () => !this.destroyRef.destroyed && sequence === this.sequence && key === this.accessKey();
    try {
      const result = await firstValueFrom(send(requestOptions(transport.signal)).pipe(
        // Apollo announces loading before a mutation returns a receipt.
        filter(response => !response.loading),
        takeUntil(this.cancel),
        takeUntil(this.changes.pipe(filter(() => key !== this.accessKey()))),
        takeUntilDestroyed(this.destroyRef),
      ), { defaultValue: null });
      if (!current()) return null;
      if (writing && lifetime?.aborted) {
        if (session?.notice() === 'notSent') return null;
        throw new TemplateError('TEMPLATE_UNCONFIRMED');
      }
      if (!result?.data || result.error) throw failure(result?.error, writing);
      return project(result.data);
    } catch (error) {
      if (!current() || (writing && lifetime?.aborted && session?.notice() === 'notSent')) return null;
      throw failure(error, writing);
    } finally {
      // Apollo wraps its network promise. Dropping the observer alone does not stop the HTTP request.
      transport.abort();
      if (sequence === this.sequence) this.writing.set(false);
    }
  }
}

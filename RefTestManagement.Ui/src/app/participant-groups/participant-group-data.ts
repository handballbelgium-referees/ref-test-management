import { computed, DestroyRef, inject, Injectable, linkedSignal, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { CombinedGraphQLErrors } from '@apollo/client/errors';
import { filter, firstValueFrom, fromEvent, NEVER, Observable, takeUntil } from 'rxjs';
import {
  AddParticipantGroupMemberGQL, AddParticipantGroupMemberInput,
  CorrectParticipantGroupMemberGQL, CorrectParticipantGroupMemberInput,
  CreateParticipantGroupGQL, CreateParticipantGroupInput, CreateParticipantGroupMutation,
  GetParticipantGroupMembersGQL, GetParticipantGroupMembersQuery, GetParticipantGroupsGQL,
  GetParticipantGroupsQuery, ParticipantGroupPurpose, RemoveParticipantGroupMemberGQL,
  RemoveParticipantGroupMemberInput, RenameParticipantGroupGQL, RenameParticipantGroupInput,
  RenewParticipantGroupMemberGQL, RenewParticipantGroupMemberInput,
  RetireParticipantGroupGQL, RetireParticipantGroupInput,
} from '../../../graphql/generated';
import { ExamSessionAccess, Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';
import { StaffRequestInterrupted } from '../auth/services/staff-transport';
import { CapabilityStatus, FeatureAction, FeatureCapabilities } from '../services/feature-capabilities';

export type GroupPage = GetParticipantGroupsQuery['participantGroups'];
export type GroupItem = GroupPage['items'][number];
export type GroupMemberPage = GetParticipantGroupMembersQuery['participantGroupMembers'];
export type GroupMember = GroupMemberPage['items'][number];
export type GroupReceipt = Pick<GroupItem, 'id' | 'version'>;
type WriteResult = CreateParticipantGroupMutation['createParticipantGroup'];
type Response<T> = { data?: T | null; error?: unknown; loading?: boolean };
type RequestKind = 'list' | 'members' | 'write';

function options(privateSignal: AbortSignal) {
  return { fetchPolicy: 'no-cache', errorPolicy: 'none', context: { queryDeduplication: false, privateSignal } } as const;
}

const refusals = [
  'GROUP_INVALID', 'GROUP_FORBIDDEN', 'GROUP_STORAGE_REQUIRED', 'GROUP_CONFIRM_DISTINCT',
  'GROUP_DUPLICATE', 'GROUP_STALE', 'GROUP_NAME_TAKEN', 'FEATURE_DISABLED', 'SETTINGS_UNAVAILABLE',
] as const;
export type GroupErrorCode = typeof refusals[number] | 'GROUP_UNAVAILABLE' | 'GROUP_OUTCOME_UNKNOWN';

export class GroupError extends Error {
  constructor(readonly code: GroupErrorCode) {
    super(code);
  }
}

// Never retain a server message, response, original error or contact in an error object.
function failure(error: unknown, writing: boolean): GroupError {
  if (error instanceof GroupError) return error;
  if (CombinedGraphQLErrors.is(error)) {
    const codes = error.errors.map(e => e.extensions?.['code']);
    if (codes.some(code => typeof code === 'string' && code.startsWith('AUTH_')))
      return new GroupError('GROUP_FORBIDDEN');
    const known = refusals.find(code => codes.length === 1 && codes[0] === code);
    if (known) return new GroupError(known);
  }
  const status = error && typeof error === 'object'
    ? 'statusCode' in error ? error.statusCode : 'status' in error ? error.status : null : null;
  if (status === 401 || status === 403) return new GroupError('GROUP_FORBIDDEN');
  return new GroupError(writing ? 'GROUP_OUTCOME_UNKNOWN' : 'GROUP_UNAVAILABLE');
}

function validVersion(value: unknown): value is string {
  return typeof value === 'string' && /^[1-9]\d{0,18}$/.test(value);
}

function receipt(payload: WriteResult, groupId?: string): GroupReceipt {
  const code = refusals.find(value => value === payload.errorCode);
  if (code) throw new GroupError(code);
  if (payload.errorCode !== null || !payload.id || (groupId && payload.id !== groupId) || !validVersion(payload.version))
    throw new GroupError('GROUP_OUTCOME_UNKNOWN');
  return { id: payload.id, version: payload.version };
}

function checkPage(page: GroupPage | GroupMemberPage, limit: number): void {
  if (typeof page.hasMore !== 'boolean' || page.items.length > limit ||
      (page.hasMore && page.items.length !== limit) ||
      page.items.some(item => !item.id || !validVersion(item.version)) ||
      new Set(page.items.map(item => item.id)).size !== page.items.length)
    throw new GroupError('GROUP_UNAVAILABLE');
}

/** Provided by the active screen. No contact data survives a request in the service. */
@Injectable()
export class ParticipantGroupData {
  private readonly auth = inject(Auth);
  private readonly permissions = inject(PermissionsService);
  private readonly features = inject(FeatureCapabilities);
  private readonly destroyRef = inject(DestroyRef);
  private readonly directory = inject(GetParticipantGroupsGQL);
  private readonly contacts = inject(GetParticipantGroupMembersGQL);
  private readonly createGroup = inject(CreateParticipantGroupGQL);
  private readonly renameGroup = inject(RenameParticipantGroupGQL);
  private readonly retireGroup = inject(RetireParticipantGroupGQL);
  private readonly addMember = inject(AddParticipantGroupMemberGQL);
  private readonly correctMember = inject(CorrectParticipantGroupMemberGQL);
  private readonly removeMember = inject(RemoveParticipantGroupMemberGQL);
  private readonly renewMember = inject(RenewParticipantGroupMemberGQL);
  private readonly writing = signal(false);
  readonly saving = this.writing.asReadonly();
  private readonly pending = new Map<RequestKind, AbortController>();

  // A sign-in ends permanently in this document. A profile refresh or unrelated
  // grant change can interrupt requests without changing ownership of a draft.
  private readonly retired = signal(false);
  private readonly viewer = computed(() => !this.retired() &&
    this.auth.authenticationState().status === 'authenticated' && this.permissions.permissions()?.length
    ? this.auth.user()?.sub : null);
  private readonly status = computed(() => this.features.status?.() ?? 'ready');
  // Only preserve the last verified projection behind the shell's lock. Current
  // permission loss still invalidates the relevant editor or picker immediately.
  private readonly actions = linkedSignal<
    { viewer: string | null | undefined; status: CapabilityStatus }, ReadonlySet<FeatureAction> | null
  >({
    source: () => ({ viewer: this.viewer(), status: this.status() }),
    computation: ({ viewer, status }, previous) => {
      if (!viewer || status === 'anonymous') return null;
      if (status !== 'ready') return previous?.source.viewer === viewer ? previous.value : null;
      return new Set((['ManageParticipantGroups', 'ImportParticipantGroups', 'CreateSessions',
        'CreateStandalone', 'SubmitForApproval'] as const).filter(action => this.features.has(action)));
    },
  });
  private readonly policies = {
    MAINTENANCE: this.policy('MAINTENANCE'),
    STANDALONE: this.policy('STANDALONE'),
    SESSION: this.policy('SESSION'),
  };

  constructor() {
    const session = this.auth.session;
    if (session) this.destroyRef.onDestroy(session.onRetire(() => {
      this.retired.set(true);
      this.close();
    }));
  }

  private policy(purpose: ParticipantGroupPurpose) {
    const allowed = computed(() => {
      const actions = this.actions();
      if (!actions || !this.permissions.hasPermission(Permissions.ParticipantGroups.View)) return false;
      if (purpose === 'MAINTENANCE') return actions.has('ManageParticipantGroups') &&
        this.permissions.hasPermission(Permissions.ParticipantGroups.Edit);
      const required = purpose === 'SESSION' ? ExamSessionAccess.create : [Permissions.RefTests.Create];
      return actions.has('ImportParticipantGroups') &&
        actions.has(purpose === 'SESSION' ? 'CreateSessions' : 'CreateStandalone') &&
        required.every(key => this.permissions.hasPermission(key)) &&
        (this.permissions.hasPermission(Permissions.RefTests.Approve) || actions.has('SubmitForApproval'));
    });
    const key = computed(() => this.viewer() && allowed() ? {} : null);
    return { key, changes: toObservable(key) };
  }

  accessKey(purpose: ParticipantGroupPurpose): object | null {
    return this.destroyRef.destroyed ? null : this.policies[purpose].key();
  }

  canUse(purpose: ParticipantGroupPurpose): boolean {
    return !!this.accessKey(purpose) && !this.auth.session?.locked() && this.status() === 'ready';
  }

  list(purpose: ParticipantGroupPurpose, search = '', offset = 0, limit = 20): Promise<GroupPage | null> {
    const variables = { purpose, search, offset, limit };
    return this.request(purpose, 'list', config => this.directory.fetch({ ...config, variables }), data => {
      const page = data.participantGroups;
      checkPage(page, limit);
      if (page.items.some(item => !Number.isInteger(item.count) || item.count < 0))
        throw new GroupError('GROUP_UNAVAILABLE');
      return page;
    });
  }

  members(purpose: ParticipantGroupPurpose, group: GroupReceipt & { count?: number },
    offset = 0, limit = 20): Promise<GroupMemberPage | null> {
    const { id: groupId, version: expectedVersion, count } = group;
    const variables = { purpose, groupId, expectedVersion, offset, limit };
    return this.request(purpose, 'members', config => this.contacts.fetch({ ...config, variables }), data => {
      const page = data.participantGroupMembers;
      checkPage(page, limit);
      // Expiry can change the visible count before a sweep advances the group revision.
      if ((count !== undefined && (page.items.length !== Math.max(0, Math.min(count - offset, limit)) ||
          page.hasMore !== (offset + limit < count))) ||
          page.items.some(item => !(Date.parse(item.expiresAtUtc) > Date.now())))
        throw new GroupError('GROUP_STALE');
      return page;
    });
  }

  create(input: CreateParticipantGroupInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.createGroup.mutate({ ...config, variables: { input } }),
      data => receipt(data.createParticipantGroup));
  }

  rename(input: RenameParticipantGroupInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.renameGroup.mutate({ ...config, variables: { input } }),
      data => receipt(data.renameParticipantGroup, input.groupId));
  }

  retire(input: RetireParticipantGroupInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.retireGroup.mutate({ ...config, variables: { input } }),
      data => receipt(data.retireParticipantGroup, input.groupId));
  }

  add(input: AddParticipantGroupMemberInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.addMember.mutate({ ...config, variables: { input } }),
      data => receipt(data.addParticipantGroupMember, input.groupId));
  }

  correct(input: CorrectParticipantGroupMemberInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.correctMember.mutate({ ...config, variables: { input } }),
      data => receipt(data.correctParticipantGroupMember, input.groupId));
  }

  remove(input: RemoveParticipantGroupMemberInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.removeMember.mutate({ ...config, variables: { input } }),
      data => receipt(data.removeParticipantGroupMember, input.groupId));
  }

  renew(input: RenewParticipantGroupMemberInput): Promise<GroupReceipt | null> {
    return this.request('MAINTENANCE', 'write', config => this.renewMember.mutate({ ...config, variables: { input } }),
      data => receipt(data.renewParticipantGroupMember, input.groupId));
  }

  close(): void {
    for (const controller of this.pending.values()) controller.abort();
    this.pending.clear();
    this.writing.set(false);
  }

  private async request<T, R>(purpose: ParticipantGroupPurpose, kind: RequestKind,
    send: (config: ReturnType<typeof options>) => Observable<Response<T>>, project: (data: T) => R): Promise<R | null> {
    if (this.destroyRef.destroyed || this.saving()) return null;
    const key = this.accessKey(purpose);
    if (!key) throw new GroupError('GROUP_FORBIDDEN');
    const writing = kind === 'write';
    const session = this.auth.session;
    if (!this.canUse(purpose) || (session && !session.fresh())) throw new GroupError('GROUP_UNAVAILABLE');
    const lifetime = session?.lifetime;
    const grants = this.permissions.permissions();
    if (writing) {
      this.close();
      this.writing.set(true);
    } else {
      this.pending.get(kind)?.abort();
    }

    const controller = new AbortController();
    this.pending.set(kind, controller);
    const current = () => this.pending.get(kind) === controller && this.accessKey(purpose) === key;
    try {
      const response = await firstValueFrom(send(options(controller.signal)).pipe(
        filter(value => !value.loading),
        takeUntil(lifetime ? fromEvent(lifetime, 'abort') : NEVER),
        takeUntil(fromEvent(controller.signal, 'abort')),
        takeUntil(this.policies[purpose].changes.pipe(filter(() => this.accessKey(purpose) !== key))),
        takeUntilDestroyed(this.destroyRef),
      ), { defaultValue: null });
      if (!current()) return null;
      if (lifetime?.aborted || grants !== this.permissions.permissions() || this.status() !== 'ready') {
        throw new StaffRequestInterrupted();
      }
      if (response?.error || !response?.data) throw failure(response?.error, writing);
      return project(response.data);
    } catch (error) {
      if (!current()) return null;
      // An interrupted panel read needs its existing manual Retry path. Never
      // resume a selection, accept a receipt or resend a command on reconnect.
      if (lifetime?.aborted || grants !== this.permissions.permissions() || error instanceof StaffRequestInterrupted) {
        if (writing) return null;
        throw new GroupError('GROUP_UNAVAILABLE');
      }
      const refusal = failure(error, writing);
      if (!writing && refusal.code === 'SETTINGS_UNAVAILABLE') throw new GroupError('GROUP_UNAVAILABLE');
      throw refusal;
    } finally {
      // Unsubscribing from Apollo's promise alone does not abort HTTP.
      controller.abort();
      if (this.pending.get(kind) === controller) {
        this.pending.delete(kind);
        if (writing) this.writing.set(false);
      }
    }
  }
}

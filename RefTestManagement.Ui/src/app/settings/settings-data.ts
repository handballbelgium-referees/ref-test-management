import { computed, DestroyRef, inject, Injectable, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import type { Apollo } from 'apollo-angular';
import {
  catchError, defaultIfEmpty, defer, filter, firstValueFrom, map, Observable, of, startWith, switchMap, takeUntil,
} from 'rxjs';
import {
  ApplyApplicationSettingsGQL, ApplyApplicationSettingsInput, ApplyApplicationSettingsMutation,
  GetApplicationSettingsGQL, GetApplicationSettingsQuery,
  PreviewApplicationSettingsGQL, PreviewApplicationSettingsInput, PreviewApplicationSettingsMutation,
} from '../../../graphql/generated';
import { Permissions } from '../auth/models/permissions';
import { Auth } from '../auth/services/auth';
import { PermissionsService } from '../auth/services/permissions';

type SettingsSnapshot = GetApplicationSettingsQuery['applicationSettings'];
const requestOptions = {
  fetchPolicy: 'no-cache',
  errorPolicy: 'none',
  context: { queryDeduplication: false },
} as const;

/** Provided by the settings page so reads and drafts end with the page's lifetime. */
@Injectable()
export class SettingsData {
  private readonly auth = inject(Auth);
  private readonly permissions = inject(PermissionsService);
  private readonly query = inject(GetApplicationSettingsGQL);
  private readonly previewMutation = inject(PreviewApplicationSettingsGQL);
  private readonly applyMutation = inject(ApplyApplicationSettingsGQL);
  private readonly destroyRef = inject(DestroyRef);
  private readonly refreshCount = signal(0);

  // An unchanged permission poll must not reset a review. Sort a copy of the shared grants.
  readonly accessKey = computed(() => {
    if (!this.auth.isAuthenticated() || !this.permissions.hasPermission(Permissions.Settings.View)) return null;
    const subject = this.auth.user()?.sub;
    return subject ? JSON.stringify([subject, [...(this.permissions.permissions() ?? [])].sort()]) : null;
  });

  private readonly request = computed(() => {
    const key = this.accessKey();
    return key ? { key, refresh: this.refreshCount() } : null;
  });

  private readonly request$ = toObservable(this.request);
  private readonly response = toSignal(this.request$.pipe(
    switchMap(request => request ? defer(() => this.query.fetch(requestOptions)).pipe(
      map(result => {
        const data = result.data?.applicationSettings;
        if (result.error || !data) return null;
        // A missing feature projection cannot be treated as an ordinary editable Boolean.
        // Queue estimates, on the other hand, are optional and must not prevent recovery.
        return data.entries.some(entry => entry.impact === 'FEATURE'
          ? !entry.feature || !entry.id || entry.access !== 'LIVE' || entry.kind !== 'BOOLEAN'
          : !!entry.feature) ? null : data;
      }),
      defaultIfEmpty(null),
      // Discard the complete error, including any partial result or server diagnostics.
      catchError(() => of(null)),
      map(data => ({ request, data })),
      startWith(null),
    ) : of(null)),
  ));

  // Hide old data synchronously, including the interval before switchMap cancels the last read.
  private readonly current = computed(() => {
    const response = this.response();
    return response?.request === this.request() ? response : null;
  });

  readonly data = computed<SettingsSnapshot | null>(() => this.current()?.data ?? null);
  readonly loading = computed(() => !!this.request() && !this.current());
  readonly failed = computed(() => this.current()?.data === null);
  readonly canEdit = computed(() => this.data()?.hosts.canEdit === true &&
    this.permissions.hasPermission(Permissions.Settings.Edit));

  refresh(): void {
    this.refreshCount.update(value => value + 1);
  }

  preview(input: PreviewApplicationSettingsInput): Promise<PreviewApplicationSettingsMutation['previewApplicationSettings'] | null> {
    return this.submit(input.revision,
      () => this.previewMutation.mutate({ ...requestOptions, variables: { input } }),
      result => result.previewApplicationSettings);
  }

  apply(input: ApplyApplicationSettingsInput): Promise<ApplyApplicationSettingsMutation['applyApplicationSettings'] | null> {
    return this.submit(input.revision,
      () => this.applyMutation.mutate({ ...requestOptions, variables: { input } }),
      result => result.applyApplicationSettings);
  }

  private async submit<T, R>(
    revision: string,
    send: () => Observable<Apollo.MutateResult<T>>,
    select: (data: T) => R,
  ): Promise<R | null> {
    const request = this.request();
    const current = () => !this.destroyRef.destroyed && request === this.request() &&
      this.canEdit() && this.data()?.revision === revision;
    if (!current()) return null;
    try {
      const result = await firstValueFrom(send().pipe(
        // Apollo announces loading before the network response. Only the response can confirm a write.
        filter(value => !value.loading),
        takeUntil(this.request$.pipe(filter(next => next !== request))),
        takeUntilDestroyed(this.destroyRef),
      ), { defaultValue: null });
      return current() && result?.data && !result.error ? select(result.data) ?? null : null;
    } catch {
      // The write may have committed. The page reconciles with an authoritative read before another save.
      return null;
    }
  }
}

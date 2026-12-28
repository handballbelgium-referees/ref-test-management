import { HttpClient } from '@angular/common/http';
import { Component, computed, inject, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { translate, TranslatePipe } from '@ngx-translate/core';
import { catchError, of, switchMap } from 'rxjs';
import { Permissions } from '../../../../auth/models/permissions';
import { PermissionsService } from '../../../../auth/services/permissions';

const tasks = [
  'overview',
  'training',
  'composition',
  'quality',
  'communication',
  'analysis',
  'translation',
  'support',
] as const;
type Task = (typeof tasks)[number];
const statuses = ['pending', 'inProgress', 'completed', 'expired'] as const;
const bands = new Set(['5–9', '10–24', '25–49', '50+']);

/** Only fixed ranges can reach the prompt, even if a future API adds fields. */
export function safeBands(value: unknown) {
  if (!value || typeof value !== 'object') return [];
  return statuses.flatMap((key) => {
    const band: unknown = Reflect.get(value, key);
    return typeof band === 'string' && bands.has(band) ? [{ key, band }] : [];
  });
}

/** Manual drafting only. No user text, current list filters or participant rows enter this component. */
@Component({
  selector: 'app-staff-assistant',
  imports: [TranslatePipe],
  templateUrl: './staff-assistant.html',
})
export class StaffAssistant {
  private readonly permissions = inject(PermissionsService);
  private readonly http = inject(HttpClient);
  protected readonly allowed = computed(
    () =>
      this.permissions.hasPermission(Permissions.Assistant.Use) &&
      this.permissions.hasPermission(Permissions.RefTests.ViewList),
  );
  protected readonly summary = toSignal(
    toObservable(this.allowed).pipe(
      switchMap((allowed) =>
        allowed
          ? this.http.get<unknown>('/Account/AssistantSummary').pipe(catchError(() => of(null)))
          : of(null),
      ),
    ),
  );
  protected readonly tasks = tasks;
  protected readonly task = signal<Task>('overview');
  protected readonly notice = signal<'copied' | 'manual' | null>(null);
  private readonly instruction = translate(() => 'assistant.prompts.' + this.task());
  private readonly guard = translate('assistant.guard');
  private readonly context = translate('assistant.context');
  private readonly labels = {
    pending: translate('assistant.pending'),
    inProgress: translate('assistant.inProgress'),
    completed: translate('assistant.completed'),
    expired: translate('assistant.expired'),
  };

  protected readonly preview = computed(() => {
    const lines = [String(this.instruction()), String(this.guard())];
    if (this.task() === 'overview' || this.task() === 'analysis') {
      const rows = safeBands(this.summary()).map(
        ({ key, band }) => this.labels[key]() + ' ' + band,
      );
      if (rows.length) lines.push(String(this.context()), ...rows);
    }
    return lines.join('\n');
  });

  protected choose(value: string) {
    const task = tasks.find((candidate) => candidate === value);
    if (task) this.task.set(task);
    this.notice.set(null);
  }

  protected async copy() {
    if (!this.allowed() || !this.summary()) return;
    const text = this.preview();
    try {
      await navigator.clipboard.writeText(text);
      if (this.preview() === text) this.notice.set('copied');
    } catch {
      this.notice.set('manual');
    }
  }
}

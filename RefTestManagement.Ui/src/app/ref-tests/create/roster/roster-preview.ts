import { afterNextRender, Component, computed, ElementRef, input, linkedSignal, output, viewChild } from '@angular/core';
import { form } from '@angular/forms/signals';
import { TranslatePipe } from '@ngx-translate/core';
import { RefTestUserListItem } from '../components/ref-test-user-list-item/ref-test-user-list-item';
import {
  applyRoster, reviewRoster, rosterRows, sameDecision, type RosterDraft,
  type RosterResolution, type RosterSelection,
} from './roster-draft';
import { validContactField, type RosterContact } from './roster-validation';

let instance = 0;

/** The owner supplies a snapshot and remains responsible for checking it before replacing its draft. */
@Component({
  selector: 'app-roster-preview',
  imports: [RefTestUserListItem, TranslatePipe],
  templateUrl: './roster-preview.html',
  host: { class: 'block min-w-0', '(keydown.escape)': 'escape($event)' },
})
export class RosterPreview {
  readonly draft = input<RosterDraft>({ rows: [], capacity: 0 });
  readonly busy = input(false);
  readonly apply = output<RosterSelection>();
  readonly cancel = output<void>();

  protected readonly prefix = 'roster-' + ++instance;
  protected readonly kinds = ['accepted', 'invalid', 'unresolved', 'skipped'] as const;
  private readonly heading = viewChild.required<ElementRef<HTMLElement>>('heading');
  private readonly candidates = computed(() => rosterRows(this.draft().rows));
  private readonly contacts = linkedSignal(() => this.candidates().map(({ firstName, lastName, email }) =>
    ({ firstName, lastName, email })));
  protected readonly fields = form(this.contacts);
  private readonly skipped = linkedSignal<RosterDraft, Set<string>>({
    source: this.draft, computation: () => new Set<string>(),
  });
  private readonly resolutions = linkedSignal(() => this.draft().resolutions ?? []);
  private readonly proposal = computed<RosterDraft>(() => {
    const contacts = this.contacts();
    return {
      ...this.draft(), resolutions: this.resolutions(),
      rows: this.candidates().map((row, i) => ({ ...row, ...contacts[i], pristine: false })),
    };
  });

  protected readonly review = computed(() => reviewRoster(this.proposal(), this.skipped()));
  protected readonly offset = linkedSignal({ source: this.draft, computation: () => 0 });
  protected readonly pageSize = 10;
  protected readonly visible = computed(() => {
    const entries = this.review().entries;
    const numbers = new Map(entries.map(({ row, index }) => [row.key, index + 1]));
    return entries.slice(this.offset(), this.offset() + this.pageSize).map(entry => {
      const errors: Partial<Record<keyof RosterContact, string>> = {};
      for (const field of ['firstName', 'lastName', 'email'] as const) {
        if (!validContactField(field, entry.row[field])) {
          errors[field] = field === 'email' ? 'roster.invalidEmail' : 'roster.invalidName';
        }
      }
      return {
        ...entry, errors,
        issues: entry.problems.map(issue => ({
          ...issue, numbers: issue.keys.map(key => numbers.get(key)).join(', '),
        })),
      };
    });
  });

  constructor() {
    afterNextRender(() => this.heading().nativeElement.focus());
  }

  protected move(direction: 1 | -1) {
    const offset = this.offset() + this.pageSize * direction;
    if (this.busy() || offset < 0 || offset >= this.review().entries.length) return;
    this.offset.set(offset);
    this.heading().nativeElement.focus();
  }

  protected invalidate(key: string) {
    this.resolutions.set(this.review().resolutions.filter(item => !item.rows.some(row => row.key === key)));
  }

  protected toggleSkip(key: string) {
    if (this.busy()) return;
    const next = new Set(this.skipped());
    if (next.has(key)) next.delete(key);
    else next.add(key);
    this.skipped.set(next);
    this.invalidate(key);
  }

  protected decide(item: RosterResolution, checked: boolean) {
    if (this.busy()) return;
    const current = this.review().resolutions.filter(previous => !sameDecision(item, previous));
    this.resolutions.set(checked ? [...current, item] : current);
  }

  protected commit(shown: ReturnType<typeof reviewRoster>) {
    if (this.busy() || shown !== this.review()) return;
    const selection = applyRoster(this.proposal(), this.skipped());
    if (selection) this.apply.emit(selection);
  }

  protected escape(event: Event) {
    event.preventDefault();
    event.stopPropagation();
    if (!this.busy()) this.cancel.emit();
  }
}

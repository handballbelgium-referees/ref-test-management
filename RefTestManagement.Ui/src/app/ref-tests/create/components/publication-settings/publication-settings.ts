import { Component, computed, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import type { RefTestPublicationInput } from '../../../../../../graphql/generated';
import { allowedPublication, PublicationDraft, publicationModes } from '../../publication-draft';

@Component({
  imports: [TranslatePipe],
  selector: 'app-publication-settings',
  templateUrl: './publication-settings.html',
  host: { class: 'block min-w-0' },
})
export class PublicationSettings {
  readonly draft = input<PublicationDraft | null>(null);
  readonly draftChange = output<PublicationDraft>();
  readonly policy = input<RefTestPublicationInput | null>();
  readonly canOverride = input(false);
  readonly readOnly = input(false);
  readonly disabled = input(false);
  protected readonly editable = computed(() =>
    this.canOverride() && !this.readOnly() && !this.policy() && !!this.draft());
  protected readonly rules = computed(() => this.policy() ?? this.draft()?.override ?? this.draft()?.defaults);
  protected readonly fields = [
    { key: 'score', label: 'publicationPanel.score', name: 'scorePublication' },
    { key: 'review', label: 'publicationCreation.review', name: 'reviewPublication' },
  ] as const;
  protected readonly choices = computed(() => {
    const draft = this.draft();
    const rules = this.rules();
    return this.fields.map(field => ({
      ...field,
      options: publicationModes.map(mode => ({
        mode,
        allowed: !!draft && !!rules && allowedPublication(draft, { ...rules, [field.key]: mode }),
      })),
    }));
  });

  protected change(field: keyof RefTestPublicationInput, value: string): void {
    const draft = this.draft();
    const rules = this.rules();
    const mode = publicationModes.find(candidate => candidate === value);
    if (!draft || !rules || !mode || !this.editable() || this.disabled()) return;
    const next = { score: rules.score, review: rules.review, [field]: mode };
    if (!allowedPublication(draft, next)) return;
    const restored = next.score === draft.defaults.score && next.review === draft.defaults.review;
    this.draftChange.emit({ ...draft, override: restored ? null : next });
  }
}

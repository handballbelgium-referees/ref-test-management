import { Component, computed, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import type { RefTestScoringInput, SessionHeaderFragment } from '../../../../../../graphql/generated';
import { editableScoring, ScoringDraft, scoringErrors, validScoringDefaults } from '../../scoring-draft';

@Component({
  imports: [TranslatePipe],
  selector: 'app-scoring-settings',
  templateUrl: './scoring-settings.html',
  host: { class: 'block min-w-0' },
})
export class ScoringSettings {
  readonly draft = input<ScoringDraft | null>(null);
  readonly draftChange = output<ScoringDraft>();
  readonly policy = input<SessionHeaderFragment['settings']['scoringPolicy']>(null);
  readonly canOverride = input(false);
  readonly readOnly = input(false);
  readonly disabled = input(false);
  readonly sectionHeading = input(false);

  protected readonly editable = computed(() =>
    this.canOverride() && !this.readOnly() && !this.policy() && !!this.draft(),
  );
  protected readonly rules = computed(() => {
    const policy = this.policy();
    if (policy) return validScoringDefaults(policy) ? policy : null;
    const draft = this.draft();
    if (!draft || !validScoringDefaults(draft.defaults)) return null;
    return { ...draft.defaults, ...draft.override };
  });
  protected readonly origin = computed(() => {
    const policy = this.policy();
    if (policy?.origin === 'UPGRADE') return 'scoring.upgrade';
    const custom = policy ? policy.origin === 'OVERRIDE' : !!this.draft()?.override;
    return custom ? 'scoring.override' : 'scoring.defaults';
  });
  protected readonly errors = computed(() => {
    const rules = this.rules();
    return rules && scoringErrors(rules);
  });
  protected readonly penalties = [
    { field: 'inCorrect', label: 'scoring.wrong' },
    { field: 'notAnswered', label: 'scoring.missed' },
  ] as const;

  protected customize(enabled: boolean): void {
    const draft = this.draft();
    if (!draft || !this.editable() || this.disabled()) return;
    this.draftChange.emit({ ...draft, override: enabled ? editableScoring(draft.defaults) : null });
  }

  protected change(patch: Partial<RefTestScoringInput>): void {
    const draft = this.draft();
    if (!draft?.override || !this.editable() || this.disabled()) return;
    this.draftChange.emit({ ...draft, override: { ...draft.override, ...patch } });
  }

  protected setPenalty(field: 'inCorrect' | 'notAnswered', value: string): void {
    this.change({ [field]: value === '-1' ? -1 : value === '0' ? 0 : NaN });
  }
}

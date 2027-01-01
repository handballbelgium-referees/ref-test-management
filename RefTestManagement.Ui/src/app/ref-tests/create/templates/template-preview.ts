import { Component, computed, inject, input } from '@angular/core';
import { TranslatePipe, TranslateService } from '@ngx-translate/core';
import type { ExamConfiguration, ExamConfigurationDraft } from '../exam-configuration-draft';
import type { TemplatePreview as SavedTemplate } from './template-data';

interface Row {
  label: string;
  current: string;
  proposed: string;
}

@Component({
  selector: 'app-template-preview',
  templateUrl: './template-preview.html',
  imports: [TranslatePipe],
})
export class TemplatePreview {
  readonly source = input<SavedTemplate | null>(null);
  readonly proposed = input<ExamConfiguration | null>(null);
  readonly setup = input<ExamConfiguration | null>(null);
  readonly effective = input<ExamConfigurationDraft | null>(null);
  readonly name = input('');
  private readonly translate = inject(TranslateService);
  protected readonly comparing = computed(() => this.effective() ? !!this.setup() : !!this.source() && !!this.proposed());

  protected readonly rows = computed(() => {
    this.translate.currentLang();
    const source = this.source();
    const proposed = this.proposed();
    const setup = this.setup();
    const effective = this.effective();
    const defaults = effective && source ? source.defaults : null;
    const current = effective ? setup && this.fields(setup, '', defaults) : source && this.fields(source, source.name);
    const next = effective && source ? this.fields(source, source.name, defaults, effective)
      : proposed && this.fields(proposed, this.name().trim());
    const labels = new Set([...Object.keys(current ?? {}), ...Object.keys(next ?? {})]);
    return Array.from(labels, (label): Row => ({
      label, current: current?.[label] ?? '—', proposed: next?.[label] ?? '—',
    }));
  });

  private fields(value: SavedTemplate | ExamConfiguration, name: string,
    defaults: SavedTemplate['defaults'] | null = null, effective?: ExamConfigurationDraft): Record<string, string> {
    const t = (key: string): string => this.translate.instant(key);
    const hidden = t('templates.restricted');
    const yesNo = (flag: boolean | null) => flag === null ? hidden : t(flag ? 'common.yes' : 'common.no');
    const selection = effective ? effective.selection : value.selection;
    const invitations = effective ? effective.schedule?.mode : value.invitationMode;
    const scoringBlocked = effective ? !effective.scoring :
      'inheritScoring' in value && !value.inheritScoring && !value.scoringOverride;
    const publicationBlocked = effective ? !effective.publication :
      'inheritPublication' in value && !value.inheritPublication && !value.publicationOverride;
    const score = scoringBlocked ? null : value.scoringOverride ?? defaults?.scoring;
    const release = publicationBlocked ? null : value.publicationOverride ?? defaults?.publication;
    const inherited = t('templates.inherited');
    const custom = t('templates.custom');
    const rows: Record<string, string> = {
      // The library label is never copied into the destination exam title.
      ...(!defaults && { 'templates.name': name || '—' }),
      'templates.count': String(value.numberOfQuestions),
      'templates.duration': String(value.maxTimeInMinutes),
      'templates.selection': selection ? t('examReview.' + selection) : hidden,
    };
    if (selection === 'FIXED') rows['templates.numbers'] = value.specificQuestionNumbers?.join(', ') || hidden;
    rows['examSchedule.automatic'] = invitations ? t('examSchedule.' + invitations) : hidden;
    rows['publicationWarnings.sendResults'] = yesNo(effective ? effective.sendAutomatedResults : value.sendAutomatedResults);
    rows['scoring.title'] = scoringBlocked ? hidden : value.scoringOverride ? custom : inherited;
    if (score) {
      rows['scoring.threshold'] = String(score.passingPercentage);
      rows['scoring.wrong'] = String(score.inCorrect);
      rows['scoring.missed'] = String(score.notAnswered);
      rows['scoring.negative'] = yesNo(score.negativeScore);
      rows['scoring.selectAll'] = yesNo(score.penalizeGuessingStrategy);
    }
    rows['publicationPanel.title'] = publicationBlocked ? hidden : value.publicationOverride ? custom : inherited;
    if (release) {
      rows['publicationPanel.score'] = t('publicationPanel.mode.' + release.score);
      rows['publicationPanel.review'] = t('publicationPanel.mode.' + release.review);
    }
    return rows;
  }
}

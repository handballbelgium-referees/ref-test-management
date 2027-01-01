import { afterNextRender, Component, ElementRef, input, output, viewChild } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { CreateExamSessionInput } from '../../../graphql/generated';
import { PublicationSettings } from '../ref-tests/create/components/publication-settings/publication-settings';
import { ScoringSettings } from '../ref-tests/create/components/scoring-settings/scoring-settings';
import { PublicationDraft } from '../ref-tests/create/publication-draft';
import { ScoringDraft } from '../ref-tests/create/scoring-draft';
import { ExamSchedule } from '../shared/components/exam-schedule/exam-schedule';
import { ScheduleDraft } from '../shared/components/exam-schedule/schedule-time';

export interface SessionReview {
  input: CreateExamSessionInput;
  scoring: ScoringDraft;
  publication: PublicationDraft;
  schedule: ScheduleDraft;
  titleName: string;
  invalidRows: boolean[];
  duplicates: Set<string>;
  validSettings: boolean;
  canConfirm: boolean;
}

export function validSessionText(value: string): boolean {
  return !!value.trim() && value.trim().length <= 256 && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
}

export function validParticipant(row: { firstName: string; lastName: string; email: string }): boolean {
  return (
    validSessionText(row.firstName) &&
    validSessionText(row.lastName) &&
    validSessionText(row.email) &&
    /^[^\s@]+@[^\s@]+$/.test(row.email.trim())
  );
}

/** A shared mailbox merits a warning. It is never a participant identifier. */
export function duplicateMailboxes(rows: { email: string }[]): Set<string> {
  const seen = new Set<string>();
  const duplicates = new Set<string>();
  for (const row of rows) {
    const email = row.email.trim().toLowerCase();
    if (email && seen.has(email)) duplicates.add(email);
    seen.add(email);
  }
  return duplicates;
}

@Component({
  selector: 'app-exam-session-review',
  imports: [ExamSchedule, ScoringSettings, PublicationSettings, TranslatePipe],
  templateUrl: './exam-session-review.html',
})
export class ExamSessionReview {
  readonly draft = input.required<SessionReview>();
  readonly requiresApproval = input.required<boolean>();
  readonly loading = input(false);
  readonly blocked = input(false);
  readonly showFixedNumbers = input(true);
  readonly offline = input(false);
  readonly error = input('');
  readonly replayDenied = input('');
  readonly back = output<void>();
  readonly cancel = output<void>();
  readonly confirm = output<void>();
  private readonly _heading = viewChild.required<ElementRef<HTMLElement>>('heading');

  constructor() {
    afterNextRender(() => this._heading().nativeElement.focus());
  }
}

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

// Keep the existing import surface for manual entry, paste and session edits.
export { duplicateMailboxes, validParticipant, validSessionText } from '../ref-tests/create/roster/roster-validation';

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

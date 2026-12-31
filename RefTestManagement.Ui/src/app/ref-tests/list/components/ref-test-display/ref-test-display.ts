import { computed, Directive, inject, input, output, TemplateRef } from '@angular/core';
import { Router } from '@angular/router';
import type { RecordedScore } from '../../../../shared/scoring-result';
import { RefTestUIHelpers } from '../../services/ref-test-ui-helpers';
import type { RefTestNode } from '../../services/types';

/** Session entries may have a submission but no attempt. The entry ID is never a route. */
export interface RefTestDisplayItem extends RecordedScore, Partial<Pick<RefTestNode,
  'title' | 'rejectionReason' | 'isAnonymized' | 'numberOfQuestions' | 'maxTimeInMinutes' |
  'invitationSent' | 'sendInvitationsAutomatically' | 'resultsSent' | 'sendResultsAutomatically' |
  'startedAt' | 'completedAt' | 'scheduledAt'>> {
  id: string;
  name: string | null;
  email: string | null;
  status: RefTestNode['status'] | null;
  submission?: {
    refTestId: string | null;
    position: number;
    submittedAtUtc: string;
    statusKey: string | null;
    excluded: boolean;
    index: number;
  };
}

export type StatusDetails = TemplateRef<{ $implicit: number }>;

@Directive()
export abstract class RefTestDisplay {
  private readonly router = inject(Router);
  protected readonly ui = inject(RefTestUIHelpers);

  readonly refTest = input.required<RefTestDisplayItem>();
  readonly selected = input.required<boolean>();
  readonly visibleColumns = input.required<Set<string>>();
  readonly canViewResults = input(false);
  readonly showCheckboxes = input(false);
  readonly canNavigate = input(true);
  readonly statusDetails = input<StatusDetails | null>(null);
  protected readonly toggleSelection = output<string>();

  protected readonly destination = computed(() => {
    const row = this.refTest();
    if (!this.canNavigate()) return null;
    return row.submission ? row.submission.refTestId : row.id;
  });

  protected isColumnVisible(column: string): boolean {
    return this.visibleColumns().has(column);
  }

  protected openAttempt(event: MouseEvent): void {
    const id = this.destination();
    // Embedded links, retry buttons and checkboxes handle their own activation.
    if (!id || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey ||
        event.shiftKey || event.altKey || (event.target as Element).closest('a, button, input, label')) return;
    void this.router.navigate(['/ref-tests', id]);
  }
}

import { NgTemplateOutlet } from '@angular/common';
import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { LocalizedDate } from '../../../../../shared/pipes/localized-date';
import { ScoringResult } from '../../../../../shared/scoring-result';
import { RefTestDisplay } from '../ref-test-display';

@Component({
  selector: 'tr[app-ref-test-table-row]',
  imports: [TranslatePipe, LocalizedDate, ScoringResult, NgTemplateOutlet, RouterLink],
  templateUrl: './ref-test-table-row.html',
  host: {
    '[class]':
      'destination() ? "hover:bg-neutral-50 transition-colors cursor-pointer" : "hover:bg-neutral-50 transition-colors cursor-default"',
    '(click)': 'openAttempt($event)',
  },
})
export class RefTestTableRow extends RefTestDisplay {}

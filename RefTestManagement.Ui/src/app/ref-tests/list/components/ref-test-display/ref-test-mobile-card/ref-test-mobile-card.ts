import { NgTemplateOutlet } from '@angular/common';
import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '@ngx-translate/core';
import { LocalizedDate } from '../../../../../shared/pipes/localized-date';
import { ScoringResult } from '../../../../../shared/scoring-result';
import { RefTestDisplay } from '../ref-test-display';

@Component({
  selector: 'app-ref-test-mobile-card',
  imports: [TranslatePipe, LocalizedDate, ScoringResult, NgTemplateOutlet, RouterLink],
  templateUrl: './ref-test-mobile-card.html',
  host: {
    '[class]': 'destination() ? "block cursor-pointer" : "block cursor-default"',
    '(click)': 'openAttempt($event)',
  },
})
export class RefTestMobileCard extends RefTestDisplay {}

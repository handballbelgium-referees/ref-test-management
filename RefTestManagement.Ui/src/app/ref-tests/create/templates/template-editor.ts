import { Component, input, model } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import type { ExamConfiguration } from '../exam-configuration-draft';
import type { TemplatePreview as SavedTemplate } from './template-data';
import { TemplatePreview } from './template-preview';

@Component({
  selector: 'app-template-editor',
  templateUrl: './template-editor.html',
  imports: [TranslatePipe, TemplatePreview],
})
export class TemplateEditor {
  readonly name = model.required<string>();
  readonly source = input.required<SavedTemplate | null>();
  readonly configuration = input.required<ExamConfiguration>();
  readonly busy = input.required<boolean>();
  readonly acknowledgementRequired = input(false);
  readonly acknowledged = model(false);
}

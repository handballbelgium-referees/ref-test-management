import { Component, input, output } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';

@Component({
  selector: 'app-ref-test-error',
  imports: [TranslatePipe],
  templateUrl: './ref-test-error.html',
  host: {
    class: 'block',
  },
})
export class RefTestError {
  readonly errorType = input.required<string>();
  readonly allowRetry = input(false);
  readonly retry = output<void>();
}

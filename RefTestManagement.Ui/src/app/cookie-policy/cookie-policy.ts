import { Component, inject } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { IdentityProviderConfig } from './identity-provider-config';

@Component({
  selector: 'app-cookie-policy',
  providers: [IdentityProviderConfig],
  imports: [TranslatePipe],
  templateUrl: './cookie-policy.html',
  host: {
    class: 'block',
  },
})
export class CookiePolicy {
  readonly provider = inject(IdentityProviderConfig);
}

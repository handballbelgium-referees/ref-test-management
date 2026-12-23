import { bootstrapApplication } from '@angular/platform-browser';
import { App } from './app/app';
import { appConfig } from './app/app.config';
import { showStartupRecovery } from './startup-recovery';

bootstrapApplication(App, appConfig).catch(() => showStartupRecovery(document, () => location.reload()));

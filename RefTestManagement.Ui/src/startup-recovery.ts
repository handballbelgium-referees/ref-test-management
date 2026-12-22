import { afterNextRender, Component, ElementRef, inject } from '@angular/core';

// The translation catalog and Angular injector may both be unavailable during bootstrap.
const recovery = {
  en: ['Unable to load RefTest', 'Please try again in a moment.', 'Try again'],
  nl: ['RefTest kan niet worden geladen', 'Probeer het over enkele ogenblikken opnieuw.', 'Opnieuw proberen'],
  fr: ['Impossible de charger RefTest', 'Veuillez réessayer dans un instant.', 'Réessayer'],
  de: ['RefTest konnte nicht geladen werden', 'Bitte versuchen Sie es gleich noch einmal.', 'Erneut versuchen'],
};

export function showStartupRecovery(doc: Document, retry: () => void, outlet?: HTMLElement): void {
  let language = doc.documentElement.lang;
  try {
    language ||= doc.defaultView?.localStorage.getItem('app-language') ?? '';
  } catch {
    // Storage can be blocked even when a reload is possible.
  }
  language ||= doc.defaultView?.navigator.language.split('-')[0] ?? 'en';
  const code = Object.hasOwn(recovery, language) ? language as keyof typeof recovery : 'en';
  const [title, message, action] = recovery[code];
  doc.documentElement.lang = code;
  doc.title = title;
  const panel = doc.createElement(outlet ? 'section' : 'main');
  panel.className = 'mx-auto my-12 max-w-[32rem] p-6 text-center';
  const heading = doc.createElement('h1');
  heading.textContent = title;
  heading.className = 'text-2xl font-bold';
  const hint = doc.createElement('p');
  hint.textContent = message;
  hint.setAttribute('role', 'alert');
  const button = doc.createElement('button');
  button.type = 'button';
  button.textContent = action;
  button.className = 'mt-4 rounded-lg bg-red-800 px-5 py-3 font-semibold text-white focus-visible:outline-2 focus-visible:outline-offset-4';
  button.addEventListener('click', () => {
    button.disabled = true;
    retry();
  }, { once: true });
  panel.append(heading, hint, button);
  (outlet ?? doc.querySelector('app-root') ?? doc.body).replaceChildren(panel);
  button.focus();
}

// The shell is already running. Render only if the failed Home navigation actually activates.
// An abandoned navigation must never replace a participant's active page.
@Component({ selector: 'app-home-recovery', template: '' })
export class HomeRecovery {
  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    afterNextRender(() => {
      const doc = host.ownerDocument;
      showStartupRecovery(doc, () => doc.defaultView?.location.reload(), host);
    });
  }
}

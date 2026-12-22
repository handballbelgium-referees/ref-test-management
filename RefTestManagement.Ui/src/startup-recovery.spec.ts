import { describe, expect, it, vi } from 'vitest';
import { showStartupRecovery } from './startup-recovery';

describe('bootstrap failure', () => {
  it.each([['en', 'Try again'], ['fr', 'Réessayer'], ['de', 'Erneut versuchen'], ['nl', 'Opnieuw proberen']])(
    'offers one explicit recovery action without a catalog (%s)', (code, action) => {
      const doc = document.implementation.createHTMLDocument('Loading...');
      doc.documentElement.lang = code;
      const retry = vi.fn();
      showStartupRecovery(doc, retry);
      expect(doc.title).not.toBe('Loading...');
      const button = doc.querySelector('button')!;
      expect(button.textContent).toBe(action);
      expect(retry).not.toHaveBeenCalled();
      button.click();
      button.click();
      expect(retry).toHaveBeenCalledTimes(1);
    });
});

it('scopes route recovery to the active outlet and leaves the shell intact', () => {
  const doc = document.implementation.createHTMLDocument();
  doc.body.innerHTML = '<app-root><header>Header</header><main><div></div></main></app-root>';
  const host = doc.querySelector('div')!;
  const retry = vi.fn();
  showStartupRecovery(doc, retry, host);
  expect(doc.querySelectorAll('main')).toHaveLength(1);
  expect(doc.querySelector('header')?.textContent).toBe('Header');
  expect(host.querySelector('[role=alert]')).toBeTruthy();
  expect(retry).not.toHaveBeenCalled();
});

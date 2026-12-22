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

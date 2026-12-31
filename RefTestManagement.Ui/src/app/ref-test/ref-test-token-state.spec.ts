import { Router } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import {
  hasRefTestStartIntent,
  REF_TEST_RECHECK,
  REF_TEST_START_INTENT,
  returnToRefTestWelcome,
  refTestInvitationTokenFromState,
  refTestSessionTokenFromState,
  resolveRefTestSessionToken,
  resolveRefTestToken,
} from './ref-test-token-state';

describe('RefTest token state', () => {
  it('only treats transient start navigation as a start request, including after navigation ends', () => {
    const click = { extras: { info: REF_TEST_START_INTENT } };
    const currentNavigation = vi.fn<() => unknown>(() => click);
    const lastSuccessfulNavigation = vi.fn(() => click);
    const router = { currentNavigation, lastSuccessfulNavigation } as unknown as Router;
    expect(hasRefTestStartIntent(router)).toBe(true);
    currentNavigation.mockReturnValue(null);
    expect(hasRefTestStartIntent(router)).toBe(true);
    // Restored history, a copied state field or a previous Start cannot authorize the next visit.
    currentNavigation.mockReturnValue({ extras: { state: { info: REF_TEST_START_INTENT } } });
    expect(hasRefTestStartIntent(router)).toBe(false);
  });

  it('returns a refused start to a clean welcome URL with only the session in history', async () => {
    const navigate = vi.fn().mockResolvedValue(true);
    await returnToRefTestWelcome({ navigate } as unknown as Router, 'rts1.test-session');
    expect(navigate).toHaveBeenCalledWith(['/ref-test/welcome'], {
      replaceUrl: true, info: REF_TEST_RECHECK, state: { refTestSessionToken: 'rts1.test-session' },
    });
  });

  it('rejects empty or malformed session handles', () => {
    for (const token of ['rts1.', 'rts1. bad', 'rts1.example ']) {
      expect(refTestSessionTokenFromState({ refTestSessionToken: token })).toBeNull();
    }
  });

  it('reads a session credential from the dedicated history state key', () => {
    expect(refTestSessionTokenFromState({ refTestSessionToken: 'rts1.session-token' })).toBe(
      'rts1.session-token',
    );
  });

  it('does not treat an invitation credential under the session key as a session', () => {
    expect(refTestSessionTokenFromState({ refTestSessionToken: 'invitation-token' })).toBeNull();
  });

  it('reads a legacy invitation credential for migration but not as a session credential', () => {
    const legacyState = { refTestToken: 'invitation-token' };

    expect(refTestInvitationTokenFromState(legacyState)).toBe('invitation-token');
    expect(refTestSessionTokenFromState(legacyState)).toBeNull();
  });

  it('accepts a session credential saved under the legacy key', () => {
    expect(refTestSessionTokenFromState({ refTestToken: 'rts1.session-token' })).toBe(
      'rts1.session-token',
    );
  });

  it('ignores missing, blank, and non-string state values', () => {
    expect(refTestSessionTokenFromState(null)).toBeNull();
    expect(refTestInvitationTokenFromState({ refTestToken: '  ' })).toBeNull();
    expect(refTestInvitationTokenFromState({ refTestToken: 42 })).toBeNull();
  });

  it('prefers an invitation route credential, then navigation state, then history state', () => {
    expect(
      resolveRefTestToken(
        'route-token',
        { refTestSessionToken: 'rts1.navigation-session' },
        { refTestToken: 'history-invitation' },
      ),
    ).toBe('route-token');
    expect(
      resolveRefTestToken(
        null,
        { refTestSessionToken: 'rts1.navigation-session' },
        { refTestToken: 'history-invitation' },
      ),
    ).toBe('rts1.navigation-session');
    expect(resolveRefTestToken(null, null, { refTestToken: 'history-invitation' })).toBe(
      'history-invitation',
    );
  });

  it('resolves only session credentials for the take route', () => {
    expect(
      resolveRefTestSessionToken(
        { refTestToken: 'invitation-token' },
        { refTestSessionToken: 'rts1.history-session' },
      ),
    ).toBe('rts1.history-session');
    expect(resolveRefTestSessionToken({ refTestToken: 'invitation-token' }, null)).toBeNull();
  });
});

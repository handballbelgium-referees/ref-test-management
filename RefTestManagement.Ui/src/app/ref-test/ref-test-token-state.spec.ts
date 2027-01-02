import { Router } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import {
  noticeRecheckReason,
  REF_TEST_RECHECK,
  refTestStartIntent,
  takeRefTestStartReceipt,
  returnToRefTestWelcome,
  refTestInvitationTokenFromState,
  refTestSessionTokenFromState,
  resolveRefTestSessionToken,
  resolveRefTestToken,
} from './ref-test-token-state';

describe('RefTest token state', () => {
  it.each([true, false])('consumes a transient receipt once (navigation active: %s)', active => {
    const click = { extras: { info: refTestStartIntent('receipt') } };
    const router = {
      currentNavigation: () => active ? click : null,
      lastSuccessfulNavigation: () => click,
    } as unknown as Router;
    expect(JSON.stringify(click)).not.toContain('receipt');
    expect(takeRefTestStartReceipt(router)).toBe('receipt');
    expect(takeRefTestStartReceipt(router)).toBeNull();
  });

  it('cannot reconstruct a start from history, a previous click or ordinary data', () => {
    const previous = { extras: { info: refTestStartIntent('receipt') } };
    const currentNavigation = vi.fn<() => unknown>();
    const router = { currentNavigation, lastSuccessfulNavigation: () => previous } as unknown as Router;
    for (const info of [undefined, { noticeReceiptId: 'receipt' }, refTestStartIntent(' '), REF_TEST_RECHECK]) {
      currentNavigation.mockReturnValue({ extras: { info, state: previous.extras } });
      expect(takeRefTestStartReceipt(router)).toBeNull();
    }
  });

  it('returns a refused start to a clean welcome URL with only the session in history', async () => {
    const navigate = vi.fn().mockResolvedValue(true);
    await returnToRefTestWelcome({ navigate } as unknown as Router, 'rts1.test-session');
    expect(navigate).toHaveBeenCalledWith(['/ref-test/welcome'], {
      replaceUrl: true, info: REF_TEST_RECHECK, state: { refTestSessionToken: 'rts1.test-session' },
    });
  });

  it.each(['changed', 'unavailable', 'uncertain'] as const)(
    'passes only the %s reason in transient info', async reason => {
      const navigate = vi.fn().mockResolvedValue(true);
      await returnToRefTestWelcome({ navigate } as unknown as Router, 'rts1.test-session', reason);
      const options = navigate.mock.calls[0][1];
      expect(options.state).toEqual({ refTestSessionToken: 'rts1.test-session' });
      expect(noticeRecheckReason(options.info)).toBe(reason);
      expect(noticeRecheckReason(options.state)).toBeNull();
    },
  );

  it('ignores untagged and unknown recheck reasons', () => {
    expect(noticeRecheckReason(REF_TEST_RECHECK)).toBeNull();
    expect(noticeRecheckReason({ reason: 'changed' })).toBeNull();
    expect(noticeRecheckReason({ kind: REF_TEST_RECHECK, reason: 'other' })).toBeNull();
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

import type { Router } from '@angular/router';

export const REF_TEST_SESSION_TOKEN_STATE_KEY = 'refTestSessionToken';
export const REF_TEST_LEGACY_TOKEN_STATE_KEY = 'refTestToken';

// Navigation info is transient. A reload of /take cannot replay the participant's Start click.
export const REF_TEST_START_INTENT = Symbol('refTestStart');
export const REF_TEST_RECHECK = Symbol('refTestRecheck');

export function hasRefTestStartIntent(router: Router): boolean {
  const navigation = router.currentNavigation() ?? router.lastSuccessfulNavigation();
  return navigation?.extras.info === REF_TEST_START_INTENT;
}

/** Recheck with the current credential. Never put it in a path, query or fragment. */
export function returnToRefTestWelcome(router: Router, token: string): Promise<boolean> {
  return router.navigate(['/ref-test/welcome'], {
    replaceUrl: true,
    info: REF_TEST_RECHECK,
    state: { [REF_TEST_SESSION_TOKEN_STATE_KEY]: token },
  });
}

const SESSION_TOKEN_PREFIX = 'rts1.';

function isStateRecord(state: unknown): state is Record<string, unknown> {
  return state !== null && typeof state === 'object';
}

function tokenFromState(state: unknown, key: string): string | null {
  if (!isStateRecord(state) || !(key in state)) return null;

  const token = state[key];
  return typeof token === 'string' && token.trim().length > 0 ? token : null;
}

export function refTestSessionTokenFromState(state: unknown): string | null {
  const sessionToken = tokenFromState(state, REF_TEST_SESSION_TOKEN_STATE_KEY);
  if (sessionToken && isRefTestSessionToken(sessionToken)) return sessionToken;

  const legacyToken = tokenFromState(state, REF_TEST_LEGACY_TOKEN_STATE_KEY);
  return legacyToken && isRefTestSessionToken(legacyToken) ? legacyToken : null;
}

export function isRefTestSessionToken(value: string): boolean {
  return value.startsWith(SESSION_TOKEN_PREFIX) &&
    value.length > SESSION_TOKEN_PREFIX.length && !/\s/.test(value);
}

export function refTestInvitationTokenFromState(state: unknown): string | null {
  const legacyToken = tokenFromState(state, REF_TEST_LEGACY_TOKEN_STATE_KEY);
  return legacyToken && !legacyToken.startsWith(SESSION_TOKEN_PREFIX) ? legacyToken : null;
}

export function resolveRefTestToken(
  routeToken: string | null,
  navigationState: unknown,
  historyState: unknown,
): string | null {
  if (routeToken?.trim()) return routeToken;

  return (
    refTestSessionTokenFromState(navigationState) ??
    refTestInvitationTokenFromState(navigationState) ??
    refTestSessionTokenFromState(historyState) ??
    refTestInvitationTokenFromState(historyState)
  );
}

export function resolveRefTestSessionToken(
  navigationState: unknown,
  historyState: unknown,
): string | null {
  return refTestSessionTokenFromState(navigationState) ?? refTestSessionTokenFromState(historyState);
}

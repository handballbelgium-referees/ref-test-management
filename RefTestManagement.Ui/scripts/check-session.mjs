// Run after a production build. Requests stay inside the fixture, including subscriptions.
import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { join } from 'node:path';
import { after, before, test } from 'node:test';
import { chromium } from 'playwright-core';

const root = join(import.meta.dirname, '../dist/RefTestManagement.Ui/browser');
let browser;
before(async () => { browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH }); });
after(() => browser?.close());

const list = 'ref-tests:view-list';
const detail = 'ref-tests:view-detail';
const questions = 'ref-tests:view-detail-questions';
const id = 'deadbeef-0000-0000-0000-000000000001';

async function open(t, path = '/ref-tests', locale = 'en') {
  const page = await browser.newPage({ locale, serviceWorkers: 'block' });
  page.setDefaultTimeout(6000);
  t.after(() => page.close());
  await page.clock.install();
  const state = {
    subject: 'AlphaOrganizer', grants: [list, detail, questions, 'ref-tests:create', 'audit-logs:view'],
    checks: 0, lists: 0, writes: 0, status: 200,
  };
  await page.addInitScript(() => {
    window.mixed = false;
    new MutationObserver(() => {
      const text = document.body?.innerText ?? '';
      if (text.includes('BetaViewer') && text.includes('Synthetic Record')) window.mixed = true;
    }).observe(document, { childList: true, subtree: true, characterData: true });
  });
  await page.route('**/*', async route => {
    const req = route.request();
    const url = new URL(req.url());
    if (url.origin !== 'https://fixture.invalid') return route.abort();
    if (req.isNavigationRequest()) return route.fulfill({ path: join(root, 'index.html') });
    if (url.pathname === '/Account/IsAuthenticated') return route.fulfill({ json: true });
    if (url.pathname === '/Account/Session') {
      state.checks++;
      const user = { name: state.subject, sub: state.subject };
      return route.fulfill({ status: state.status, json: { user, permissions: state.grants } });
    }
    if (url.pathname === '/graphql') {
      const op = req.postDataJSON();
      if (op.query.startsWith('mutation')) state.writes++;
      if (op.operationName === 'GetRefTests') state.lists++;
      const node = {
        __typename: 'RefTest', id, title: null, name: 'Synthetic Record', firstName: 'Synthetic',
        lastName: 'Record', email: 'fixture@example.invalid', status: 'PENDING', isAnonymized: false,
        createdAt: '2026-01-01', numberOfQuestions: 2, maxTimeInMinutes: 30,
        delivery: { invitation: null, result: null }, questions: [], selectedAnswerIds: [],
      };
      const empty = { edges: [], totalCount: 0, pageInfo: { hasNextPage: false, endCursor: null } };
      return route.fulfill({ json: { data: {
        enabledLanguages: ['en', 'fr', 'nl', 'de'], scoreConfiguration: { passingPercentage: 70 },
        resultsEmailDelayMinutes: 30, refTestTitles: empty, refTest: node, auditLogs: empty,
        refTests: { ...empty, totalCount: 1, edges: [{ cursor: 'one', node }] },
      } } });
    }
    const path = join(root, url.pathname);
    return existsSync(path) ? route.fulfill({ path }) : route.abort();
  });
  await page.goto('https://fixture.invalid' + path);
  await page.locator('app-organizer > router-outlet + *').first().waitFor({ state: 'attached' });
  if (path === '/ref-tests' || path.startsWith('/ref-tests/' + id)) {
    await page.getByText('Synthetic Record', { exact: false }).first().waitFor();
  }
  // Detail operations initialize the list facade as well. Count all initial requests
  // before changing the grants so that only a post-revocation read fails the test.
  await page.waitForLoadState('networkidle');
  return { page, state };
}

for (const [label, path, subject, grants] of [
  ['different user without grants', '/ref-tests', 'BetaViewer', []],
  ['different user with equal grants', '/ref-tests', 'BetaViewer', null],
  ['list revoked', '/ref-tests', 'AlphaOrganizer', []],
  ['create revoked', '/ref-tests/create', 'AlphaOrganizer', [list]],
  ['detail revoked', '/ref-tests/' + id + '/details', 'AlphaOrganizer', [list]],
  ['parent revoked', '/ref-tests/' + id + '/questions', 'AlphaOrganizer', [questions]],
  ['child revoked', '/ref-tests/' + id + '/questions', 'AlphaOrganizer', [detail]],
  ['audit revoked', '/audit-logs', 'AlphaOrganizer', ['ref-tests:*']],
]) {
  test(label, async t => {
    const { page, state } = await open(t, path);
    const lists = state.lists;
    state.subject = subject;
    if (grants) state.grants = grants;
    await page.clock.fastForward(61000);
    await page.locator('app-home').waitFor();
    await page.clock.fastForward(61000);
    assert.equal(await page.locator('app-organizer').count(), 0);
    assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|fixture@example/);
    assert.equal(await page.evaluate(() => window.mixed), false);
    assert.equal(state.lists, lists);
    assert.equal(state.writes, 0);
  });
}

test('reordered grants preserve the view and a restored page revalidates before display', async t => {
  const { page, state } = await open(t);
  const old = await page.locator('app-organizer').elementHandle();
  state.grants.reverse();
  await Promise.all([page.waitForResponse('**/Account/Session'), page.clock.fastForward(61000)]);
  assert.equal(state.checks, 2);
  assert.equal(await old.isVisible(), true);
  assert.equal(state.lists, 1);
  await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true })));
  assert.equal(await old.isVisible(), false);
  state.subject = 'BetaViewer';
  await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
  await page.locator('app-home').waitFor();
  assert.equal(await old.isVisible(), false);
  assert.equal(state.writes, 0);
});

// Run after a production build. Requests stay inside the fixture, including subscriptions.
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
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
const id = Buffer.concat([Buffer.from('RefTest:'), Buffer.alloc(16, 251)]).toString('base64url');

async function open(t, path = '/ref-tests', locale = 'en', { delivery = {}, hasTouch = false, completed = false, holdFirst = false, publish = false, editing = false, organizer = 'AlphaOrganizer' } = {}) {
  const page = await browser.newPage({ locale, hasTouch, serviceWorkers: 'block' });
  page.setDefaultTimeout(Number(process.env.REF_TEST_FIXTURE_TIMEOUT_MS) || 6000);
  t.after(() => page.close());
  await page.clock.install();
  const state = {
    subject: organizer, grants: [list, detail, questions, 'ref-tests:send-invitations',
      'ref-tests:send-results', 'ref-tests:update-details', 'ref-tests:create', 'audit-logs:view'],
    checks: 0, lists: 0, details: 0, detailIds: [], writes: 0, status: 200, delivery,
  };
  if (publish || editing) state.grants.push('ref-tests:update-configuration', 'ref-tests:update-notifications');
  await page.addInitScript(publish => {
    const originalFetch = window.fetch;
    window.streams = { active: 0, opened: 0 };
    window.fetch = function(url, init) {
      if (!/RefTests?Updated/.test(init?.body)) return originalFetch.call(this, url, init);
      if (publish && /RefTestUpdated/.test(init.body)) {
        const stream = new ReadableStream({
          start(controller) {
            window.publishDetail = event => {
              const data = JSON.stringify({ data: { refTestUpdated: event } });
              controller.enqueue(new TextEncoder().encode('event: next\ndata: ' + data + '\n\n'));
            };
          },
        });
        return Promise.resolve(new Response(stream, { headers: { 'Content-Type': 'text/event-stream' } }));
      }
      window.streams.active++;
      window.streams.opened++;
      return new Promise((_, reject) => init.signal.addEventListener('abort', () => {
        window.streams.active--;
        reject(new DOMException('Aborted', 'AbortError'));
      }, { once: true }));
    };
    window.mixed = false;
    new MutationObserver(() => {
      const text = document.body?.innerText ?? '';
      if (text.includes('BetaViewer') && text.includes('Synthetic Record')) window.mixed = true;
    }).observe(document, { childList: true, subtree: true, characterData: true });
  }, publish);
  await page.route('**/*', async route => {
    const req = route.request();
    const url = new URL(req.url());
    if (url.origin !== 'https://fixture.invalid') return route.abort();
    if (req.isNavigationRequest()) return route.fulfill({ path: join(root, 'index.html') });
    if (url.pathname === '/Account/IsAuthenticated') return route.fulfill({ json: !state.signedOut });
    if (url.pathname === '/Account/CancelReturn') {
      assert.equal(req.method(), 'POST');
      assert.equal(req.headers()['x-organizer-return-protocol'], '3');
      const reference = req.headers()['x-organizer-cancellation'];
      const claims = state.claims ??= new Set();
      const canceled = state.canceled ??= new Set();
      const attempt = reference?.startsWith('cancel-') ? reference.slice(7) : undefined;
      const accepted = !!attempt && (canceled.has(attempt) || !claims.has(attempt));
      if (accepted) {
        claims.add(attempt);
        canceled.add(attempt);
      }
      state.cancelObserved?.resolve(accepted);
      if (state.loseCancellation) return route.abort();
      return route.fulfill({ json: { canceled: accepted } });
    }
    if (url.pathname === '/Account/CompleteReturn') {
      assert.equal(req.method(), 'POST');
      assert.equal(req.headers()['x-organizer-return-protocol'], '3');
      const reference = req.headers()['x-organizer-return'];
      const target = req.headers()['x-organizer-target'];
      const claims = state.claims ??= new Set();
      const allowed = state.grants.includes(detail) && (target !== 'questions' || state.grants.includes(questions));
      const accepted = reference === state.subject + '-fixture' && allowed && !claims.has(reference);
      if (accepted) claims.add(reference);
      if (state.loseClaim) return route.abort();
      return route.fulfill({ json: { accepted } });
    }
    if (url.pathname === '/Account/Session') {
      state.checks++;
      const user = { name: state.subject, sub: state.subject };
      const response = { status: state.status, json: state.malformed ? { user } : {
        user, permissions: [...state.grants], returnReference: state.subject + '-fixture',
        returnCancellation: state.legacy ? undefined : 'cancel-' + state.subject + '-fixture',
      } };
      const held = state.hold;
      if (held) {
        state.hold = undefined;
        held.started.resolve();
        await held.release.promise;
      }
      try {
        await route.fulfill(response);
      } finally {
        held?.done.resolve();
      }
      return;
    }
    if (url.pathname === '/graphql') {
      const op = req.postDataJSON();
      if (op.query.startsWith('mutation')) state.writes++;
      if (op.operationName === 'GetRefTestById') {
        state.details++;
        state.detailIds.push(op.variables.id);
      }
      if (op.operationName === 'GetRefTests') {
        state.lists++;
        if (!state.grants.includes(list)) return route.fulfill({ status: 403 });
      }
      // A partial result silently turns a cache hit on Back into a network request.
      const owner = state.subject === organizer;
      const node = {
        __typename: 'RefTest', id, editRevision: state.revision ?? '1',
        title: editing ? { __typename: 'RefTestTitle', id: state.title ?? 'Alpha', value: state.title ?? 'Alpha' } : null, name: owner ? (state.firstName ?? 'Synthetic') + ' Record' : 'Other Record',
        firstName: owner ? (state.firstName ?? 'Synthetic') : 'Other', invitationSent: false, resultsSent: false,
        sendInvitationsAutomatically: false, sendResultsAutomatically: false, language: 'EN',
        scheduledAt: null, startedAt: null, completedAt: null, rejectionReason: null,
        questionScore: null, answerScore: null, questionTotal: null, answerTotal: null, percentage: null,
        lastName: 'Record', email: 'fixture@example.invalid', status: completed ? 'COMPLETED' : 'PENDING', isAnonymized: false,
        createdAt: '2026-01-01', numberOfQuestions: 2, maxTimeInMinutes: 30,
        delivery: { __typename: 'Delivery', invitation: null, result: null, ...state.delivery }, questions: [], selectedAnswerIds: [],
      };
      Object.assign(node, state.changes);
      if (op.operationName === 'GetRefTests' && state.partialList) delete node.rejectionReason;
      if (op.operationName === 'GetRefTestById' && state.omit) delete node[state.omit];
      if (op.operationName === 'GetRefTests' && state.staleList) {
        node.title = { __typename: 'RefTestTitle', id: 'Alpha', value: 'Alpha' };
        node.sendInvitationsAutomatically = node.sendResultsAutomatically = false;
        await state.staleList.promise;
      }
      if (editing && op.query.startsWith('mutation')) {
        state.lastInput = op.variables.input;
        if (state.reject) {
          state.revision = '3';
          return route.fulfill({ json: { errors: [{ message: 'Conflict', extensions: { code: 'CONCURRENT_MODIFICATION' } }] } });
        }
        const field = op.operationName[0].toLowerCase() + op.operationName.slice(1);
        state.revision = '4';
        return route.fulfill({ json: { data: {
          [field]: { refTest: { ...node, editRevision: state.revision }, errors: [] },
        } } });
      }
      if (state.redacted && op.operationName !== state.priorProjection) Object.assign(node, {
        name: '*** ***', firstName: '***', lastName: '***', email: '***', isAnonymized: true,
      });
      if (op.operationName === 'UpdateRefTestDetails') {
        state.lastInput = op.variables.input;
        if (state.rejectParticipant) {
          state.revision = '2';
          state.changes = { lastName: 'Winner' };
          return route.fulfill({ json: { errors: [
            { message: 'Conflict', extensions: { code: 'CONCURRENT_MODIFICATION' } },
          ] } });
        }
        state.revision = String(Number(node.editRevision) + 1);
        state.firstName = op.variables.input.firstName;
        state.changes = { ...state.changes, lastName: op.variables.input.lastName };
        if (state.holdParticipant) {
          state.holdParticipant.started.resolve();
          await state.holdParticipant.release.promise;
        }
        const refTest = { ...node, firstName: state.firstName, name: state.firstName + ' Record' };
        return route.fulfill({ json: { data: { updateRefTestDetails: { refTest, errors: [] } } } });
      }
      const empty = { __typename: 'RefTestsConnection', edges: [], totalCount: 0, pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null } };
      const errors = op.operationName === 'GetRefTests' && state.partialError ? [{
        message: 'Fixture field unavailable', path: ['refTests', 'edges', 0, 'node', 'rejectionReason'],
      }] : undefined;
      return route.fulfill({ json: { errors, data: {
        enabledLanguages: ['en', 'fr', 'nl', 'de'], scoreConfiguration: { passingPercentage: 70 },
        resultsEmailDelayMinutes: 30, refTestTitles: empty, refTest: node,
        auditLogs: state.audit ? { ...empty, __typename: 'AuditLogsConnection', totalCount: 1, edges: [{
          __typename: 'AuditLogsEdge', cursor: '1', node: {
            __typename: 'AuditLog', seqId: 1, id: '1', streamId: 'fbfbfbfb-fbfb-fbfb-fbfb-fbfbfbfbfbfb',
            version: 1, data: '{}', type: 'RefTestCreated', timestamp: '2026-01-01T10:00:00Z',
            actorName: 'System', actorEmail: '', headers: '{}', nodeId: id,
          },
        }] } : empty,
        refTests: { ...empty, totalCount: 1, edges: [{ __typename: 'RefTestsEdge', cursor: 'one', node }] },
      } } });
    }
    const path = join(root, url.pathname);
    return existsSync(path) ? route.fulfill({ path }) : route.abort();
  });
  const initial = holdFirst && holdSession(t, state);
  await page.goto('https://fixture.invalid' + path);
  if (initial) {
    await initial.started.promise;
    return { page, state, initial };
  }
  await page.locator('app-organizer > router-outlet + *').first().waitFor({ state: 'attached' });
  if (path === '/ref-tests' || path.startsWith('/ref-tests/' + id)) {
    await page.getByText('Synthetic Record', { exact: false }).filter({ visible: true }).first().waitFor();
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

function holdSession(t, state) {
  const held = {
    started: Promise.withResolvers(), release: Promise.withResolvers(), done: Promise.withResolvers(),
  };
  state.hold = held;
  t.after(() => held.release.resolve());
  return held;
}

async function transition(page, type) {
  await page.evaluate(event => window.dispatchEvent(new PageTransitionEvent(event, { persisted: true })), type);
}

for (const order of ['older first', 'fresh first']) {
  for (const change of ['switch', 'equal grants', 'revoked']) {
    test('restore during a poll: ' + change + ', ' + order, { timeout: 25000 }, async t => {
      const { page, state } = await open(t);
      const old = holdSession(t, state);
      await page.clock.fastForward(61000);
      await old.started.promise;
      await transition(page, 'pagehide');
      await page.evaluate(() => {
        window.exposed = false;
        const host = document.querySelector('app-organizer');
        const inspect = () => {
          if (host.isConnected && (!host.hidden || !host.inert)) window.exposed = true;
        };
        inspect();
        new MutationObserver(inspect).observe(host, { attributes: true });
        requestAnimationFrame(function frame() {
          inspect();
          if (host.isConnected) requestAnimationFrame(frame);
        });
      });
      if (change !== 'revoked') state.subject = 'BetaViewer';
      if (change !== 'equal grants') state.grants = [];
      const fresh = holdSession(t, state);
      const request = page.waitForRequest('**/Account/Session');
      await transition(page, 'pageshow');
      await request;
      await fresh.started.promise;
      if (order === 'older first') {
        old.release.resolve();
        await old.done.promise;
      }
      assert.equal(await page.locator('app-organizer').isVisible(), false);
      fresh.release.resolve();
      await page.locator('app-home').waitFor();
      old.release.resolve();
      await old.done.promise;
      await page.clock.fastForward(100);
      assert.equal(await page.evaluate(() => window.exposed), false);
      assert.equal(await page.locator('app-organizer').count(), 0);
      assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|fixture@example/);
      assert.equal(state.checks, 3);
      assert.equal(state.lists, 1);
      assert.equal(state.writes, 0);
    });
  }
}

async function interrupt(page, state, status) {
  state.status = status;
  await Promise.all([page.waitForResponse('**/Account/Session'), page.clock.fastForward(61000)]);
  await page.locator('app-home').waitFor();
  assert.equal(await page.locator('app-organizer').count(), 0);
  assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|fixture@example/);
}

for (const locale of ['en', 'fr', 'nl', 'de']) {
  test(locale + ' keyboard retry restores only a fresh list and resumes periodic checks', async t => {
    const { page, state } = await open(t, '/ref-tests', locale);
    await page.setViewportSize({ width: 320, height: 760 });
    for (let cycle = 0; cycle < 2; cycle++) {
      await interrupt(page, state, 503);
      const retry = page.locator('main [role=alert] button').first();
      await retry.waitFor();
      assert.equal(await retry.evaluate(el => document.activeElement === el), true);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
      state.status = 200;
      const previous = state.checks;
      await page.clock.fastForward(61000);
      assert.equal(state.checks, previous);
      await page.keyboard.press('Enter');
      await page.getByText('Synthetic Record', { exact: false }).filter({ visible: true }).first().waitFor();
      assert.equal(state.checks, previous + 1);
      assert.equal(state.lists, cycle + 2);
    }
    await Promise.all([page.waitForResponse('**/Account/Session'), page.clock.fastForward(61000)]);
    assert.equal(state.writes, 0);
    assert.equal(state.checks, 6);
  });
}

test('expired session offers sign-in without a redirect loop', async t => {
  const { page, state } = await open(t);
  let logins = 0;
  await page.route('**/Account/Login*', route => {
    logins++;
    return route.fulfill({ contentType: 'text/html', body: '<main>Sign in</main>' });
  });
  await interrupt(page, state, 401);
  const login = page.locator('app-home button').first();
  await login.waitFor();
  assert.equal(await page.locator('main [role=alert]').count(), 0);
  assert.equal(new URL(page.url()).pathname, '/');
  assert.equal(state.lists, 1);
  assert.equal(logins, 0);
  await login.click();
  await page.waitForURL('**/Account/Login*');
  assert.equal(new URL(page.url()).searchParams.get('returnUrl'), '/');
  assert.equal(logins, 1);
});

test('a malformed Session response retires the view and requires an explicit retry', async t => {
  const { page, state } = await open(t);
  state.malformed = true;
  await interrupt(page, state, 200);
  await page.clock.fastForward(61000);
  assert.equal(state.checks, 2);
  state.malformed = false;
  await page.locator('app-home [role=alert] button').first().click();
  await page.locator('app-organizer').waitFor();
  assert.equal(state.checks, 3);
  assert.equal(state.writes, 0);
});

for (const scenario of ['denied', 'different account', 'revoked', 'cancel']) {
  test('no automatic return after ' + scenario, async t => {
    const { page, state } = await open(t);
    await interrupt(page, state, scenario === 'denied' ? 403 : 503);
    const alert = page.locator('main [role=alert]');
    await alert.waitFor();
    if (scenario !== 'denied') {
      state.status = 200;
      if (scenario === 'different account') state.subject = 'BetaViewer';
      if (scenario === 'revoked') state.grants = [];
      if (scenario === 'cancel') await alert.locator('button').last().click();
      await alert.locator('button').first().click();
      await page.getByText(state.subject, { exact: false }).first().waitFor();
    }
    if (scenario === 'revoked' || scenario === 'denied') {
      await page.getByText('Access denied.', { exact: true }).waitFor();
    }
    assert.equal(state.lists, 1);
    assert.equal(state.writes, 0);
    assert.equal(new URL(page.url()).pathname, '/');
  });
}

test('fresh access preserves the same form through two suspensions and one resumed poll', { timeout: 25000 }, async t => {
  const { page, state } = await open(t, '/ref-tests/create');
  const field = page.locator('#title-autocomplete-input');
  await field.fill('Draft fixture');
  const original = await field.elementHandle();
  state.grants.reverse();
  for (let cycle = 0; cycle < 2; cycle++) {
    await transition(page, 'pagehide');
    const fresh = holdSession(t, state);
    await transition(page, 'pageshow');
    await fresh.started.promise;
    await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
    assert.equal(await original.isVisible(), false);
    assert.equal(await page.locator('app-organizer').evaluate(host => host.inert), true);
    fresh.release.resolve();
    await field.waitFor();
    assert.equal(await original.isVisible(), true);
    assert.equal(await original.inputValue(), 'Draft fixture');
  }
  await Promise.all([page.waitForResponse('**/Account/Session'), page.clock.fastForward(61000)]);
  assert.equal(state.checks, 4);
  assert.equal(state.writes, 0);
});

for (const status of [401, 403, 503]) {
  test('restoring an organizer after HTTP ' + status + ' fails closed', async t => {
    const { page, state } = await open(t);
    await transition(page, 'pagehide');
    state.status = status;
    await transition(page, 'pageshow');
    await page.locator('app-home').waitFor();
    assert.equal(await page.locator('app-organizer').count(), 0);
    assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|fixture@example/);
    if (status === 503) {
      state.status = 200;
      await page.locator('main [role=alert] button').first().click();
      await page.locator('app-organizer').waitFor();
      await page.waitForLoadState('networkidle');
    } else if (status === 403) {
      await page.getByText('Access denied.', { exact: true }).waitFor();
    } else {
      await page.locator('app-home button').first().waitFor();
    }
    assert.equal(state.checks, status === 503 ? 3 : 2);
    assert.equal(state.lists, status === 503 ? 2 : 1);
    assert.equal(state.writes, 0);
  });
}

for (const [label, remaining] of [['parent', [questions]], ['child', [detail]]]) {
  test('restoring the questions page after losing the ' + label + ' grant', async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/questions');
    const lists = state.lists;
    await transition(page, 'pagehide');
    state.grants = remaining;
    await transition(page, 'pageshow');
    await page.getByText('Access denied.', { exact: true }).waitFor();
    assert.equal(await page.locator('app-organizer').count(), 0);
    assert.equal(state.lists, lists);
    assert.equal(state.writes, 0);
  });
}

test('reduced access to an allowed page replaces the old view and reads fresh data', async t => {
  const { page, state } = await open(t);
  const old = await page.locator('app-organizer').elementHandle();
  await transition(page, 'pagehide');
  state.grants = [list];
  const query = page.waitForResponse(response =>
    response.url().endsWith('/graphql') && response.request().postDataJSON()?.operationName === 'GetRefTests');
  await transition(page, 'pageshow');
  await query;
  await page.locator('app-organizer').waitFor();
  assert.equal(await old.evaluate(el => el.isConnected), false);
  assert.equal(state.lists, 2);
  assert.equal(state.writes, 0);
});

test('complete list fixture is reusable on ordinary same-session Back', async t => {
  const { page, state } = await open(t);
  await page.locator('app-cookie-banner a').click();
  await page.locator('app-organizer').waitFor({ state: 'detached' });
  await page.goBack();
  await page.locator('app-organizer').waitFor();
  await page.waitForLoadState('networkidle');
  assert.equal(state.lists, 1);
});

for (const timing of ['before', 'after', 'public first']) {
  for (const grants of ['none', 'equal']) {
    test('Back ' + timing + ' account switch resolves with ' + grants + ' grants', { timeout: 20000 }, async t => {
      const { page, state } = await open(t);
      const visitPolicy = async () => {
        await page.locator('app-cookie-banner a').click();
        await page.waitForURL('**/cookies');
        await page.locator('app-organizer').waitFor({ state: 'detached' });
      };
      if (timing === 'public first') await visitPolicy();
      await transition(page, 'pagehide');
      state.subject = 'BetaViewer';
      if (grants === 'none') state.grants = [];
      const fresh = holdSession(t, state);
      await transition(page, 'pageshow');
      await page.waitForFunction(() => !document.body.innerText.includes('AlphaOrganizer'));
      await fresh.started.promise;
      await page.evaluate(() => {
        window.stale = false;
        const inspect = () => {
          if (/AlphaOrganizer|Synthetic Record/.test(document.body.innerText)) window.stale = true;
        };
        const frame = () => { inspect(); requestAnimationFrame(frame); };
        frame();
        new MutationObserver(inspect).observe(document.body, {
          attributes: true, subtree: true, characterData: true, childList: true,
        });
      });
      if (timing !== 'public first') await visitPolicy();
      if (timing !== 'after') {
        await page.goBack();
        await page.clock.fastForward(250);
        assert.equal(await page.locator('app-organizer').count(), 0);
      }
      fresh.release.resolve();
      await fresh.done.promise;
      if (timing === 'after') {
        await page.locator('header').getByText('BetaViewer').waitFor();
        assert.equal(new URL(page.url()).pathname, '/cookies');
        await page.goBack();
      }
      await page.locator('app-home').waitFor();
      await page.clock.fastForward(61000);
      assert.equal(await page.evaluate(() => window.stale), false);
      assert.equal(state.lists, 1);
      assert.equal(state.writes, 0);
    });
  }
}

for (const view of ['lists', 'details']) {
  for (const kind of ['invitation', 'result']) {
    for (const status of ['queued', 'processing']) {
      test('pause ' + view + ' during ' + status + ' ' + kind, async t => {
        const path = view === 'lists' ? '/ref-tests' : '/ref-tests/' + id + '/details';
        const { page, state } = await open(t, path, 'en', { delivery: { [kind]: status } });
        const streams = () => page.evaluate(() => window.streams);
        const initial = await streams();
        assert.equal(initial.active, 1);
        const reads = state[view];
        await transition(page, 'pagehide');
        await page.clock.fastForward(status === 'queued' ? 5500 : 35500);
        const fresh = holdSession(t, state);
        await transition(page, 'pageshow');
        await fresh.started.promise;
        await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
        await page.clock.fastForward(5000);
        await page.waitForLoadState('networkidle');
        assert.equal(state[view], reads);
        assert.deepEqual(await streams(), { active: 0, opened: initial.opened });
        const operation = view === 'lists' ? 'GetRefTests' : 'GetRefTestById';
        const refreshed = () => page.waitForResponse(r => r.url().endsWith('/graphql') &&
          r.request().postDataJSON().operationName === operation);
        const refresh = refreshed();
        fresh.release.resolve();
        await refresh;
        await page.waitForLoadState('networkidle');
        assert.equal(state[view], reads + 1);
        assert.deepEqual(await streams(), { active: 1, opened: initial.opened + 1 });
        state.delivery = {};
        await Promise.all([refreshed(), page.clock.fastForward(10500)]);
        await page.waitForLoadState('networkidle');
        await page.clock.fastForward(12000);
        assert.equal(state[view], reads + 2);
        assert.equal(state.writes, 0);
      });
    }
  }
}

for (const outcome of ['switch', 'revoked', 'deadline']) {
  test('no pending delivery traffic on ' + outcome, async t => {
    const { page, state } = await open(t, '/ref-tests', 'en', { delivery: { invitation: 'queued' } });
    await transition(page, 'pagehide');
    await page.clock.fastForward(5500);
    if (outcome === 'switch') state.subject = 'BetaViewer';
    if (outcome === 'revoked') state.grants = [];
    const fresh = holdSession(t, state);
    await transition(page, 'pageshow');
    await fresh.started.promise;
    await page.clock.fastForward(outcome === 'deadline' ? 10001 : 5000);
    if (outcome === 'deadline') await page.locator('app-home').waitFor();
    fresh.release.resolve();
    await page.locator('app-home').waitFor();
    await page.clock.fastForward(15000);
    assert.deepEqual(await page.evaluate(() => window.streams), { active: 0, opened: 1 });
    assert.equal(state.lists, 1);
    assert.equal(state.writes, 0);
  });
}

async function openInvitation(t, locale = 'en', touch = false) {
  const { page, state } = await open(t, '/ref-tests', locale, { hasTouch: touch });
  const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
  const cookie = page.locator('app-cookie-banner button').first();
  if (await cookie.count()) await cookie.click();
  await page.locator('tbody input[type=checkbox]').first().check();
  await page.locator('app-ref-test-actions button:visible')
    .filter({ hasText: text.ref_tests.list.actions.send_invitation }).first().click();
  const dialog = page.getByRole('dialog');
  await dialog.waitFor();
  assert.equal(await page.evaluate(() => document.body.style.overflow), 'hidden');
  return { page, state, dialog };
}

for (const locale of ['en', 'fr', 'nl', 'de']) {
  test(locale + ' dialog regains focus and Escape works immediately on verified resume', async t => {
    const { page, state, dialog } = await openInvitation(t, locale);
    const last = dialog.getByRole('button').last();
    await last.focus();
    await transition(page, 'pagehide');
    const fresh = holdSession(t, state);
    await transition(page, 'pageshow');
    await fresh.started.promise;
    fresh.release.resolve();
    await dialog.waitFor();
    assert.ok(await last.evaluate(el => document.activeElement === el));
    await page.keyboard.press('Tab');
    assert.ok(await dialog.getByRole('button').first().evaluate(el => document.activeElement === el));
    await page.keyboard.press('Shift+Tab');
    assert.ok(await last.evaluate(el => document.activeElement === el));
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'detached' });
    assert.ok(await page.evaluate(() => document.activeElement.closest('app-ref-test-actions') !== null));
    assert.equal(await page.evaluate(() => document.body.style.overflow), '');
    assert.equal(state.writes, 0);
  });
}

for (const [locale, status] of [['en', 401], ['nl', 403], ['fr', 503], ['de', 200]]) {
  test(locale + ' forced dialog teardown unlocks Home after ' + status, async t => {
    const touch = status === 503 || status === 403;
    const { page, state } = await openInvitation(t, locale, touch);
    await page.setViewportSize(touch ? { width: 360, height: 580 } : { width: 1280, height: 480 });
    await transition(page, 'pagehide');
    state.status = status;
    if (status === 200) state.subject = 'BetaViewer';
    await transition(page, 'pageshow');
    await page.locator('app-home').waitFor();
    await page.waitForLoadState('networkidle');
    assert.equal(await page.evaluate(() => document.body.style.overflow), '');
    assert.ok(await page.evaluate(() => document.activeElement.closest('app-home') !== null));
    await page.evaluate(() => window.scrollTo(0, 0));
    if (touch) {
      const session = await page.context().newCDPSession(page);
      for (const [type, y] of [['touchStart', 450], ['touchMove', 310], ['touchMove', 110], ['touchEnd', 0]]) {
        await session.send('Input.dispatchTouchEvent', { type, touchPoints: y ? [{ x: 180, y }] : [] });
      }
    } else await page.mouse.wheel(0, 1200);
    await page.waitForFunction(() => window.scrollY > 0);
    assert.equal(state.writes, 0);
  });
}

for (const edit of [false, true]) {
  test((edit ? 'edit details' : 'results') + ' dialog releases the scroll lock on timeout', async t => {
    const { page, state } = await open(t, edit ? '/ref-tests/' + id + '/details' : '/ref-tests',
      'en', { completed: !edit });
    await page.locator('app-cookie-banner button').first().click();
    if (edit) await page.locator('app-details-card button').first().click();
    else {
      await page.locator('tbody input[type=checkbox]').first().check();
      await page.locator('app-ref-test-actions button:visible').filter({ hasText: 'Send Result' }).first().click();
    }
    await page.getByRole('dialog').waitFor();
    assert.equal(await page.evaluate(() => document.body.style.overflow), 'hidden');
    await transition(page, 'pagehide');
    const fresh = holdSession(t, state);
    await transition(page, 'pageshow');
    await fresh.started.promise;
    await page.clock.fastForward(10001);
    await page.locator('app-home [role=alert]').first().waitFor();
    assert.equal(await page.evaluate(() => document.body.style.overflow), '');
    assert.equal(state.writes, 0);
  });
}

test('dialog falls back to its first control when the old one is disabled', async t => {
  const { page, dialog } = await openInvitation(t);
  await dialog.getByRole('button').last().focus();
  await transition(page, 'pagehide');
  await page.locator('[role=dialog] button').last().evaluate(el => { el.disabled = true; });
  await transition(page, 'pageshow');
  await dialog.waitFor();
  assert.ok(await dialog.getByRole('button').first().evaluate(el => el === document.activeElement));
});

for (const mode of ['unchanged', 'conflict', 'temporary failure', 'removed']) {
  test('detail edit on resume: ' + mode, { timeout: 25000 }, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details');
    await page.locator('app-cookie-banner button').first().click();
    const edit = page.locator('app-details-card button').first();
    await edit.click();
    const field = page.locator('#participantFirstName');
    await field.fill('Draft');
    await field.evaluate(input => input.setSelectionRange(1, 4));
    const previous = await field.elementHandle();
    const pending = Promise.withResolvers();
    const started = Promise.withResolvers();
    t.after(() => pending.resolve());
    let broken = mode === 'temporary failure';
    const recovery = Promise.withResolvers();
    t.after(() => recovery.resolve());
    let retries = 0;
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName === 'GetRefTestById') {
        started.resolve();
        await pending.promise;
        if (broken) return route.fulfill({ status: 503, json: {} });
        if (mode === 'temporary failure') {
          retries++;
          await recovery.promise;
        }
        if (mode === 'removed') return route.fulfill({ json: { data: {
          refTest: { __typename: 'RefTestNotFoundError', message: 'Unavailable' },
        } } });
      }
      return route.fallback();
    });
    if (mode === 'conflict') state.firstName = 'Updated';
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await started.promise;
    await page.waitForTimeout(500);
    assert.ok(await previous.evaluate(el => el.isConnected));
    pending.resolve();
    if (mode === 'removed') {
      await page.waitForURL('**/ref-tests');
      assert.equal(await field.count(), 0);
    } else {
      const dialog = page.getByRole('dialog');
      const save = dialog.locator('button').last();
      if (broken) {
        const retry = dialog.getByRole('button', { name: 'Retry' });
        await retry.waitFor({ timeout: 14000 });
        assert.ok(await save.isDisabled());
        broken = false;
        await retry.focus();
        await page.keyboard.press('Enter');
        await dialog.getByRole('status').first().waitFor();
        const inside = () => dialog.evaluate(el => el.contains(document.activeElement));
        assert.ok(await inside());
        await page.keyboard.press('Enter');
        await page.clock.runFor(550);
        assert.ok(await inside());
        assert.equal(retries, 1);
        assert.equal(state.writes, 0);
        const next = dialog.locator('#participantLastName');
        await next.focus();
        recovery.resolve();
        await save.click({ trial: true });
        await page.clock.runFor(650);
        assert.ok(await next.evaluate(el => document.activeElement === el));
      }
      assert.equal(await field.inputValue(), 'Draft');
      if (mode === 'conflict') {
        await dialog.getByRole('alert').first().waitFor();
        assert.ok(await save.isDisabled());
        await page.keyboard.press('Escape');
        await edit.click();
        assert.equal(await field.inputValue(), 'Updated');
        assert.equal(state.writes, 0);
        await field.fill('Saved');
        await save.click();
        await field.waitFor({ state: 'detached' });
        await edit.click();
        assert.equal(await field.inputValue(), 'Saved');
        assert.equal(state.writes, 1);
        return;
      } else {
        await save.click({ trial: true });
        if (mode === 'unchanged') {
          assert.deepEqual(await previous.evaluate(el =>
            [el === document.activeElement, el.selectionStart, el.selectionEnd]), [true, 1, 4]);
        }
      }
    }
    assert.equal(state.writes, 0);
  });
}

test('leaving a detail stops its watch before another page resumes', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  const back = JSON.parse(readFileSync(join(root, 'i18n/en.json'), 'utf8')).ref_tests.detail.back;
  await page.getByRole('button', { name: back, exact: true }).click();
  await page.waitForURL('**/ref-tests');
  await page.waitForLoadState('networkidle');
  const before = state.details;
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await page.locator('app-organizer').waitFor();
  await page.waitForLoadState('networkidle');
  assert.equal(state.details, before);
  assert.equal(state.writes, 0);
});

test('repeated suspension restores the original control once', async t => {
  const { page, state, dialog } = await openInvitation(t);
  const last = dialog.getByRole('button').last();
  await last.focus();
  await last.evaluate(el => {
    window.restores = 0;
    el.addEventListener('focus', () => window.restores++);
  });
  await transition(page, 'pagehide');
  const first = holdSession(t, state);
  await transition(page, 'pageshow');
  await first.started.promise;
  await transition(page, 'pagehide');
  const current = holdSession(t, state);
  await transition(page, 'pageshow');
  await current.started.promise;
  first.release.resolve();
  await first.done.promise;
  assert.equal(await dialog.count(), 0);
  current.release.resolve();
  await dialog.waitFor();
  assert.ok(await last.evaluate(el => document.activeElement === el));
  assert.equal(await page.evaluate(() => window.restores), 1);
  await page.keyboard.press('Escape');
  await dialog.waitFor({ state: 'detached' });
  assert.equal(state.writes, 0);
});

test('recovery respects deliberate focus on a public link', async t => {
  const { page, state } = await open(t);
  state.status = 503;
  await transition(page, 'pagehide');
  const held = holdSession(t, state);
  await transition(page, 'pageshow');
  await held.started.promise;
  const link = page.locator('app-cookie-banner a');
  await link.focus();
  assert.ok(await link.evaluate(el => document.activeElement === el));
  held.release.resolve();
  await page.locator('app-home [role=alert]').first().waitFor();
  assert.ok(await link.evaluate(el => document.activeElement === el));
  assert.equal(state.writes, 0);
});

test('focus stays in the editor when refresh disables Save', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  await page.locator('app-details-card button').first().click();
  const dialog = page.getByRole('dialog');
  await page.locator('#participantFirstName').fill('Draft');
  await dialog.getByRole('button').last().focus();
  const hold = Promise.withResolvers();
  t.after(() => hold.resolve());
  await page.route('**/graphql', async route => {
    if (route.request().postDataJSON().operationName === 'GetRefTestById') await hold.promise;
    await route.fallback();
  });
  await transition(page, 'pagehide');
  const first = holdSession(t, state);
  await transition(page, 'pageshow');
  await first.started.promise;
  await transition(page, 'pagehide');
  first.release.resolve();
  await transition(page, 'pageshow');
  await dialog.waitFor();
  await page.waitForTimeout(300);
  assert.ok(await dialog.getByRole('button').last().isDisabled());
  assert.ok(await dialog.evaluate(el => el.contains(document.activeElement)));
  await page.keyboard.press('Escape');
  await dialog.waitFor({ state: 'detached' });
  assert.equal(state.writes, 0);
});

for (const mode of ['resume', 'different account', 'leave']) {
  test('interrupted title search: ' + mode, { timeout: 20000 }, async t => {
    const { page, state } = await open(t, '/ref-tests/create');
    const field = page.locator('#title-autocomplete-input');
    const requests = [];
    const started = Promise.withResolvers();
    const held = Promise.withResolvers();
    t.after(() => held.resolve());
    await page.route('**/graphql', async route => {
      const op = route.request().postDataJSON();
      if (['GetRefTestTitles', 'ResolveTitleMatch'].includes(op.operationName)) {
        requests.push(op.operationName === 'ResolveTitleMatch' ? 'exact' : 'search');
        if (requests.length === 1) {
          started.resolve();
          await held.promise;
        }
      }
      await route.fallback();
    });
    await field.fill('Training');
    await started.promise;
    await transition(page, 'pagehide');
    if (mode === 'different account') state.subject = 'BetaViewer';
    const fresh = holdSession(t, state);
    await transition(page, 'pageshow');
    await fresh.started.promise;
    if (mode === 'leave') await page.locator('app-cookie-banner a').click();
    await page.clock.fastForward(600);
    assert.deepEqual(requests, ['search']);
    fresh.release.resolve();
    await fresh.done.promise;
    held.resolve();
    if (mode === 'resume') await field.waitFor();
    else await page.locator('app-organizer').waitFor({ state: 'detached' });
    await page.clock.fastForward(11000);
    await page.waitForLoadState('networkidle');
    if (mode === 'resume') {
      assert.equal(await field.inputValue(), 'Training');
      assert.equal(await page.locator('#title-autocomplete-error').count(), 0);
      assert.equal(requests.filter(kind => kind === 'search').length, 2);
      assert.ok(requests.filter(kind => kind === 'exact').length <= 1);
    } else assert.deepEqual(requests, ['search']);
    assert.equal(state.writes, 0);
  });
}

test('resumed title paging merges overlapping pages once and stops at the last cursor', async t => {
  const { page, state } = await open(t, '/ref-tests/create');
  const field = page.locator('#title-autocomplete-input');
  const cursors = [];
  const held = Promise.withResolvers();
  const started = Promise.withResolvers();
  t.after(() => held.resolve());
  await page.route('**/graphql', async route => {
    const op = route.request().postDataJSON();
    if (op.operationName !== 'GetRefTestTitles') return route.fallback();
    const after = op.variables.after;
    cursors.push(after ?? null);
    if (cursors.length === 1) {
      started.resolve();
      await held.promise;
    }
    const edges = (after ? ['A', 'B'] : ['A']).map(key => ({
      __typename: 'RefTestTitlesEdge', cursor: key,
      node: { __typename: 'RefTestTitle', id: key, value: 'Training ' + key },
    }));
    return route.fulfill({ json: { data: { refTestTitles: {
      __typename: 'RefTestTitlesConnection', edges, totalCount: 2,
      pageInfo: { __typename: 'PageInfo', hasNextPage: !after, endCursor: after ? 'B' : 'A' },
    } } } });
  });
  await field.fill('Training');
  await started.promise;
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await field.waitFor();
  await field.focus();
  held.resolve();
  const options = page.locator('#title-autocomplete-options [role=option]');
  await options.first().waitFor();
  const scroll = () => options.first().evaluate(el => el.parentElement.parentElement.dispatchEvent(new Event('scroll')));
  await scroll();
  await options.nth(1).waitFor();
  await scroll();
  await page.waitForLoadState('networkidle');
  assert.deepEqual(await options.allInnerTexts(), ['Training A', 'Training B']);
  assert.deepEqual(cursors, [null, null, 'A']);
  assert.equal(state.writes, 0);
});

for (const path of ['/', '/cookies']) {
  for (const late of [false, true]) {
    test('first visit interrupted on ' + path + ' late=' + late, { timeout: 18000 }, async t => {
      const { page, state, initial } = await open(t, path, 'en', { holdFirst: true });
      await transition(page, 'pagehide');
      state.subject = 'BetaViewer';
      state.grants = [];
      if (!late) {
        initial.release.resolve();
        await initial.done.promise;
      }
      const current = holdSession(t, state);
      await transition(page, 'pageshow');
      await current.started.promise;
      assert.equal(await page.getByText('AlphaOrganizer', { exact: true }).count(), 0);
      current.release.resolve();
      await page.locator('header').getByText('BetaViewer').waitFor();
      initial.release.resolve();
      await initial.done.promise;
      await page.waitForLoadState('networkidle');
      assert.equal(state.checks, 2);
      await Promise.all([page.waitForResponse('**/Account/Session'), page.clock.fastForward(61000)]);
      assert.equal(state.checks, 3);
      assert.equal(state.writes, 0);
      assert.ok(await page.locator('header').getByText('BetaViewer').isVisible());
    });
  }
}

for (const outcome of ['old response', 'temporary failure', 'deleted', 'idle', 'configuration', 'notifications', 'missing', 'idle deletion', 'timeout']) {
  test('retirement precedes refresh completion: ' + outcome, { timeout: 20000 }, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details', 'en', { publish: true });
    await page.locator('app-cookie-banner button').first().click();
    const card = outcome === 'configuration' ? 'test-info' : outcome === 'notifications' ? 'status-info' : 'details';
    await page.locator('app-' + card + '-card button').first().click();
    const dialog = page.getByRole('dialog');
    await dialog.waitFor();
    if (card === 'details') await page.locator('#participantFirstName').fill('Draft');
    const pending = Promise.withResolvers();
    const started = Promise.withResolvers();
    t.after(() => pending.resolve());
    if (!outcome.startsWith('idle')) {
      await page.route('**/graphql', async route => {
        if (route.request().postDataJSON().operationName === 'GetRefTestById') {
          started.resolve();
          await pending.promise;
          if (outcome === 'timeout') return route.abort('timedout');
          if (outcome === 'missing') return route.fulfill({ json: { data: { refTest: null } } });
          if (outcome === 'temporary failure') return route.fulfill({ status: 503, json: {} });
        }
        return route.fallback();
      });
      await page.evaluate(() => window.publishDetail = undefined);
      await transition(page, 'pagehide');
      await transition(page, 'pageshow');
      await started.promise;
    }
    await page.waitForFunction(() => !!window.publishDetail);
    const firstFrame = await page.evaluate(async ([id, deleted]) => {
      window.publishDetail({
        __typename: deleted ? 'RefTestDeleted' : 'RefTestAnonymized',
        id, status: 'PENDING', name: '*** ***', email: '***',
      });
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      return !document.querySelector('[role=dialog]') && !document.body.innerText.includes('Synthetic Record');
    }, [id, outcome === 'deleted' || outcome === 'idle deletion']);
    assert.ok(firstFrame);
    await dialog.waitFor({ state: 'detached', timeout: 1200 });
    await page.waitForURL('**/ref-tests');
    if (outcome === 'old response') await page.waitForTimeout(1200);
    await page.waitForFunction(() => document.activeElement?.tagName === 'H1' && document.body.style.overflow === '');
    const stale = page.getByText('Synthetic Record', { exact: false });
    assert.equal(await stale.count(), 0);
    pending.resolve();
    await page.waitForLoadState('networkidle');
    assert.equal(await stale.count(), 0);
    if (outcome === 'old response') {
      state.redacted = true;
      const before = state.details;
      await page.goBack();
      await page.locator('app-details-card').waitFor();
      assert.ok(state.details > before);
      await page.waitForLoadState('networkidle');
      assert.equal(await stale.count(), 0);
      assert.equal(await dialog.count(), 0);
    }
    assert.equal(state.writes, 0);
  });
}

async function openEditor(t, config, locale = 'en') {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details', locale, { editing: true });
  await page.locator('app-cookie-banner button').first().click();
  const opener = page.locator(config ? 'app-test-info-card button' : 'app-status-info-card button').first();
  await opener.click();
  const dialog = page.getByRole('dialog');
  const save = dialog.locator('button').last();
  await dialog.waitFor();
  await page.waitForLoadState('networkidle');
  return { page, state, dialog, save, opener };
}

async function refreshEditor(page, state, changes = {}) {
  Object.assign(state, { changes, title: 'Beta', revision: '2' });
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await page.locator('app-test-info-card').getByText('Beta', { exact: true }).waitFor();
}

for (const field of ['duration', 'results', 'invitations']) {
  test('editor reconciles untouched values before saving ' + field, async t => {
    const config = field === 'duration';
    const { page, state, dialog, save } = await openEditor(t, config);
    if (config) await dialog.locator('#maxTimeInMinutes').fill('40');
    else await dialog.locator(field === 'results' ? '#sendResultsAutomatically' : '#sendInvitationsAutomatically').check();
    state.staleList = Promise.withResolvers();
    t.after(() => state.staleList.resolve());
    await refreshEditor(page, state, config ? {} : field === 'results'
      ? { sendInvitationsAutomatically: true } : { sendResultsAutomatically: true });
    state.staleList.resolve();
    await page.waitForLoadState('networkidle');
    if (config) assert.equal(await dialog.locator('#title-autocomplete-input').inputValue(), 'Beta');
    await save.click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(state.writes, 1);
    assert.equal(state.lastInput.expectedRevision, '2');
    if (config) {
      assert.equal(state.lastInput.title.id, 'Beta');
      assert.equal(state.lastInput.maxTimeInMinutes, 40);
    } else {
      const changed = field === 'results' ? 'sendResultsAutomatically' : 'sendInvitationsAutomatically';
      assert.deepEqual(state.lastInput, { id, expectedRevision: '2', [changed]: true });
    }
  });
}

for (const config of [true, false]) {
  const name = config ? 'configuration' : 'notifications';
  test('editor blocks during failed and pending reads and never replays ' + name, async t => {
    const { page, state, dialog, save } = await openEditor(t, config);
    const field = dialog.locator(config ? '#maxTimeInMinutes' : '#sendResultsAutomatically');
    if (config) await field.fill('40');
    else await field.check();
    const held = Promise.withResolvers();
    const entered = Promise.withResolvers();
    t.after(() => held.resolve());
    let broken = true;
    await page.route('**/graphql', async route => {
      if (broken && route.request().postDataJSON().operationName === 'GetRefTestById') {
        entered.resolve();
        await held.promise;
        return route.fulfill({ status: 503, json: {} });
      }
      return route.fallback();
    });
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await entered.promise;
    await dialog.locator('button:disabled').last().waitFor();
    assert.ok(await save.isDisabled());
    await field.press('Enter');
    held.resolve();
    const retry = dialog.getByRole('alert').getByRole('button');
    await retry.waitFor();
    assert.ok(await save.isDisabled());
    assert.equal(state.writes, 0);
    broken = false;
    state.reject = true;
    state.title = 'Beta';
    await retry.click();
    await retry.waitFor({ state: 'hidden' });
    await save.click();
    await page.waitForLoadState('networkidle');
    assert.equal(state.writes, 1);
    assert.ok(await dialog.isVisible());
    assert.ok(config ? await field.inputValue() === '40' : await field.isChecked());
    state.reject = false;
    await save.click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(state.writes, 2);
    assert.equal(state.lastInput.expectedRevision, '3');
  });

  test('editor refuses an incomplete response and retains the draft ' + name, async t => {
    const { page, state, dialog, save } = await openEditor(t, config);
    const field = dialog.locator(config ? '#maxTimeInMinutes' : '#sendResultsAutomatically');
    if (config) await field.fill('40');
    else await field.check();
    state.omit = config ? 'editRevision' : 'invitationSent';
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const retry = dialog.getByRole('alert').getByRole('button');
    await retry.waitFor();
    assert.ok(await save.isDisabled());
    assert.equal(state.writes, 0);
    state.omit = undefined;
    await retry.click();
    await retry.waitFor({ state: 'hidden' });
    assert.ok(config ? await field.inputValue() === '40' : await field.isChecked());
    await save.click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(state.writes, 1);
  });

  for (const locale of ['en', 'fr', 'nl', 'de']) {
    test('editor conflict stays readable ' + name + ' ' + locale, async t => {
      const { page, state, dialog, save, opener } = await openEditor(t, config, locale);
      if (config) await dialog.locator('#maxTimeInMinutes').fill('40');
      else await dialog.locator('#sendResultsAutomatically').check();
      await refreshEditor(page, state, config ? { maxTimeInMinutes: 45 } : { resultsSent: true });
      const alert = dialog.getByRole('alert').first();
      await alert.waitFor();
      assert.ok(await save.isDisabled());
      assert.ok(!(await alert.innerText()).includes('ref_tests.'));
      for (const width of [320, 360, 1280]) {
        await page.setViewportSize({ width, height: width < 400 ? 580 : 800 });
        await alert.scrollIntoViewIfNeeded();
        assert.ok(await alert.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      }
      await alert.getByRole('button').focus();
      await page.keyboard.press('Escape');
      await dialog.waitFor({ state: 'hidden' });
      await opener.click();
      await dialog.waitFor();
      assert.equal(await dialog.getByRole('alert').count(), 0);
      assert.equal(state.writes, 0);
    });
  }
}

for (const form of ['configuration', 'creation']) {
  test('only a resolved title can be submitted from ' + form, { timeout: 24000 }, async t => {
    const creating = form === 'creation';
    const { page, state } = creating ? await open(t, '/ref-tests/create', 'en', { editing: true })
      : await openEditor(t, true);
    const field = page.locator('#title-autocomplete-input');
    const save = creating ? page.locator('app-create-ref-tests button[type=submit]')
      : page.getByRole('dialog').locator('button').last();
    const held = Promise.withResolvers();
    const started = Promise.withResolvers();
    t.after(() => held.resolve());
    await page.route('**/graphql', async route => {
      const op = route.request().postDataJSON();
      if (!['GetRefTestTitles', 'ResolveTitleMatch'].includes(op.operationName)) return route.fallback();
      const term = op.variables.value ?? op.variables.where?.value?.contains;
      if (term === 'Pending') {
        started.resolve();
        await held.promise;
      }
      const edges = term ? [{ __typename: 'RefTestTitlesEdge', cursor: term,
        node: { __typename: 'RefTestTitle', id: term, value: term } }] : [];
      return route.fulfill({ json: { data: { refTestTitles: {
        __typename: 'RefTestTitlesConnection', edges, totalCount: edges.length,
        pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
      } } } });
    });
    const option = page.locator('#title-autocomplete-options [role=option]').first();
    if (creating) {
      await page.locator('app-cookie-banner button').first().click();
      const fields = page.locator('app-ref-test-user-list-item input');
      for (const [i, value] of ['Test', 'User', 'test@example.invalid'].entries()) await fields.nth(i).fill(value);
      await field.fill('Alpha');
      await option.click();
    }
    await save.click({ trial: true });
    await field.fill('Pending');
    await started.promise;
    assert.ok(await save.isDisabled());
    await field.press('Enter');
    if (!creating) {
      await refreshEditor(page, state);
      assert.equal(await field.inputValue(), 'Pending');
      assert.ok(await save.isDisabled());
      await page.getByRole('button', { name: 'Discard edits and reload' }).click();
      await page.waitForFunction(() => document.getElementById('title-autocomplete-input')?.value === 'Beta');
    }
    await field.press('ControlOrMeta+a');
    await field.press('Backspace');
    assert.equal(await field.inputValue(), '');
    // Exercise the handler as well as waiting for the form to render its disabled state.
    await save.dispatchEvent('click');
    await page.waitForFunction(button => button.disabled, await save.elementHandle());
    assert.equal(state.writes, 0);
    await field.fill('Chosen');
    held.resolve();
    await option.waitFor();
    assert.equal(await option.innerText(), 'Chosen');
    assert.equal(state.writes, 0);
    await field.press(creating ? 'Tab' : 'Enter');
    assert.equal(await field.inputValue(), 'Chosen');
    await save.click();
    await page.waitForLoadState('networkidle');
    assert.equal(state.writes, 1);
    assert.deepEqual(state.lastInput.title, { id: 'Chosen' });
  });
}

test('a proposed title needs a successful exact check and a separate save', async t => {
  const { page, state, dialog, save } = await openEditor(t, true);
  const title = dialog.locator('#title-autocomplete-input');
  let checks = 0;
  await page.route('**/graphql', route => {
    const op = route.request().postDataJSON();
    if (op.operationName === 'ResolveTitleMatch' && ++checks === 1) {
      return route.fulfill({ json: { errors: [{ message: 'Unavailable' }] } });
    }
    return route.fallback();
  });
  await title.fill('Proposal');
  await dialog.locator('#title-autocomplete-empty-results').waitFor();
  await title.press('Enter');
  await dialog.locator('#title-autocomplete-error').waitFor();
  assert.ok(await save.isDisabled());
  await title.fill('Replacement');
  await dialog.locator('#title-autocomplete-empty-results').waitFor();
  await title.press('Enter');
  await save.click({ trial: true });
  assert.equal(checks, 2);
  assert.equal(state.writes, 0);
  await save.click();
  await dialog.waitFor({ state: 'hidden' });
  assert.deepEqual(state.lastInput.title, { name: 'Replacement' });
  assert.equal(state.writes, 1);
});

test('returning to the same spelling cannot reuse an obsolete title check', async t => {
  const { page, state, dialog, save } = await openEditor(t, true);
  const title = dialog.locator('#title-autocomplete-input');
  const held = Promise.withResolvers();
  const first = Promise.withResolvers();
  t.after(() => held.resolve());
  let exact = 0;
  await page.route('**/graphql', async route => {
    const op = route.request().postDataJSON();
    if (op.operationName !== 'ResolveTitleMatch') return route.fallback();
    if (++exact === 1) {
      first.resolve();
      await held.promise;
      return route.fallback();
    }
    return route.fulfill({ json: { data: { refTestTitles: {
      __typename: 'RefTestTitlesConnection', totalCount: 1,
      edges: [{ __typename: 'RefTestTitlesEdge', cursor: 'current',
        node: { __typename: 'RefTestTitle', id: 'current', value: 'Repeat' } }],
      pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
    } } } });
  });
  const check = async () => {
    await title.fill('Repeat');
    await dialog.locator('#title-autocomplete-empty-results').waitFor();
    await title.press('Enter');
  };
  await check();
  await first.promise;
  await title.fill('Other');
  await check();
  await save.click({ trial: true });
  assert.equal(exact, 2);
  held.resolve();
  await page.waitForLoadState('networkidle');
  assert.equal(state.writes, 0);
  await save.click();
  await dialog.waitFor({ state: 'hidden' });
  assert.deepEqual(state.lastInput.title, { id: 'current' });
});

const interruptedSearches = ['success', 'failure'].flatMap(late =>
  ['refocus', 'creation', 'configuration'].map(variant => ({ late, variant })));
for (const { late, variant } of interruptedSearches) {
  test('refocus during interrupted title page two ignores late ' + late + ' ' + variant, { timeout: 22000 }, async t => {
    const { page, state } = variant === 'configuration' ? await openEditor(t, true)
      : await open(t, '/ref-tests/create');
    const field = page.locator('#title-autocomplete-input');
    const cursors = [];
    let exact = 0;
    const second = Promise.withResolvers();
    const refreshing = Promise.withResolvers();
    const releaseSecond = Promise.withResolvers();
    const releaseFirst = Promise.withResolvers();
    t.after(() => { releaseFirst.resolve(); releaseSecond.resolve(); });
    await page.route('**/graphql', async route => {
      const op = route.request().postDataJSON();
      if (op.operationName === 'ResolveTitleMatch') {
        exact++;
        return route.fallback();
      }
      if (op.operationName !== 'GetRefTestTitles') return route.fallback();
      const after = op.variables.after ?? null;
      const attempt = cursors.push(after);
      if (after === 'old') {
        second.resolve();
        await releaseSecond.promise;
        if (late === 'failure') return route.fulfill({ json: { errors: [{ message: 'Unavailable' }] } });
      }
      if (attempt === 3) {
        refreshing.resolve();
        await releaseFirst.promise;
      }
      const keys = attempt === 1 ? ['old'] : after === 'old' ? ['obsolete'] :
        after === 'fresh' ? ['fresh', 'last'] : ['fresh'];
      const edges = keys.map(key => ({
        __typename: 'RefTestTitlesEdge', cursor: key,
        node: { __typename: 'RefTestTitle', id: key, value: 'Training ' + key },
      }));
      return route.fulfill({ json: { data: { refTestTitles: {
        __typename: 'RefTestTitlesConnection', edges, totalCount: 2,
        pageInfo: { __typename: 'PageInfo', hasNextPage: !after, endCursor: keys.at(-1) },
      } } } });
    });
    const options = page.locator('#title-autocomplete-options [role=option]');
    const scroll = () => options.first().evaluate(el => el.parentElement.parentElement.dispatchEvent(new Event('scroll')));
    await field.fill('Training');
    await options.first().waitFor();
    await scroll();
    await second.promise;
    await field.blur();
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await field.focus();
    if (variant !== 'refocus') await field.fill('Training ');
    await refreshing.promise;
    if (variant !== 'refocus') await field.fill(' Training ');
    assert.equal(await options.count(), 0);
    await field.blur();
    await field.focus();
    if (late === 'failure') releaseSecond.resolve();
    releaseFirst.resolve();
    await options.first().waitFor();
    assert.deepEqual(await options.allInnerTexts(), ['Training fresh']);
    releaseSecond.resolve();
    await scroll();
    await options.nth(1).waitFor();
    await scroll();
    await page.waitForLoadState('networkidle');
    assert.deepEqual(await options.allInnerTexts(), ['Training fresh', 'Training last']);
    assert.deepEqual(cursors, [null, 'old', null, 'fresh']);
    assert.equal(exact, 0);
    assert.equal(state.writes, 0);
    await field.press('ArrowDown');
    await field.press('Enter');
    await page.waitForFunction(() => document.getElementById('title-autocomplete-input')?.value === 'Training fresh');
    assert.equal(exact, 0);
  });
}

for (const locale of ['en', 'fr', 'nl', 'de']) {
  for (const mode of ['invitation', 'result', 'resize', 'widen']) {
    test(locale + ' Escape recovers focus after mobile action ' + mode, async t => {
      const result = mode === 'result';
      const { page, state } = await open(t, '/ref-tests', locale, { hasTouch: true, completed: result });
      const mobile = { width: 360, height: 580 };
      await page.locator('app-cookie-banner button').first().click();
      const actions = page.locator('app-ref-test-actions');
      const toggle = actions.locator('button[aria-expanded]');
      if (mode === 'resize') {
        await page.locator('tbody input[type=checkbox]').first().check();
      } else {
        await page.setViewportSize(mobile);
        await page.locator('app-ref-test-mobile-list input[type=checkbox]').first().check();
        await toggle.click();
      }
      const labels = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8')).ref_tests.list.actions;
      await actions.locator('button:visible').filter({ hasText: result ? labels.send_result : labels.send_invitation }).first().click();
      const dialog = page.getByRole('dialog');
      await dialog.waitFor();
      if (mode === 'resize') await page.setViewportSize(mobile);
      if (mode === 'widen') await page.setViewportSize({ width: 900, height: 600 });
      const last = dialog.getByRole('button').last();
      await last.focus();
      await transition(page, 'pagehide');
      await transition(page, 'pageshow');
      await dialog.waitFor();
      await page.waitForFunction(button => document.activeElement === button, await last.elementHandle());
      await page.keyboard.press('Escape');
      await dialog.waitFor({ state: 'detached' });
      if (mode === 'widen') {
        assert.ok(await page.evaluate(() => {
          const active = document.activeElement;
          return !!active?.closest('app-list-ref-tests') && active.getClientRects().length > 0 &&
            active.matches('button:not([disabled]), h1');
        }));
      } else {
        assert.ok(await toggle.evaluate(el => document.activeElement === el && el.getClientRects().length > 0));
      }
      assert.equal(await page.evaluate(() => document.body.style.overflow), '');
      assert.equal(state.writes, 0);
    });
  }
}

for (const editor of ['participant', 'configuration', 'notifications']) {
  test('retirement without a live event: ' + editor, { timeout: 18000 }, async t => {
    const participant = editor === 'participant';
    const { page, state } = participant ? await open(t, '/ref-tests/' + id + '/details')
      : await openEditor(t, editor === 'configuration');
    if (participant) {
      await page.locator('app-cookie-banner button').first().click();
      await page.locator('app-details-card button').first().click();
      await page.locator('#participantFirstName').fill('Draft');
    } else if (editor === 'configuration') await page.locator('#maxTimeInMinutes').fill('40');
    else await page.locator('#sendResultsAutomatically').check();
    const held = Promise.withResolvers();
    t.after(() => held.resolve());
    const blocked = participant ? 'GetRefTestById' : 'GetRefTests';
    const incoming = participant ? 'GetRefTests' : 'GetRefTestById';
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName === blocked) await held.promise;
      return route.fallback();
    });
    state.priorProjection = blocked;
    state.redacted = true;
    const read = page.waitForResponse(r => r.url().endsWith('/graphql') &&
      r.request().postDataJSON().operationName === incoming);
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const { data } = await (await read).json();
    assert.ok((participant ? data.refTests.edges[0].node : data.refTest).isAnonymized);
    await page.getByRole('dialog').waitFor({ state: 'detached', timeout: 1200 });
    await page.waitForTimeout(1300);
    assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record/);
    held.resolve();
    await page.waitForURL('**/ref-tests');
    await page.waitForLoadState('networkidle');
    assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record/);
    assert.equal(state.writes, 0);
  });
}

test('T89-04 a warm list cannot supply missing retirement evidence', async t => {
  const { page, state, dialog } = await openEditor(t, true);
  await dialog.locator('#maxTimeInMinutes').fill('40');
  state.redacted = true;
  state.partialList = true;
  state.omit = 'rejectionReason';
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await page.getByRole('button', { name: 'Retry' }).waitFor();
  await page.waitForLoadState('networkidle');
  assert.equal(await dialog.count(), 0);
  assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record|fixture@example/);
  assert.equal(state.writes, 0);
});

test('T83 a complete mask beats an incomplete list during configuration', async t => {
  const { page, state, dialog } = await openEditor(t, true);
  await dialog.locator('#maxTimeInMinutes').fill('40');
  state.redacted = true;
  state.partialList = true;
  state.omit = 'editRevision';
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await page.waitForURL('**/ref-tests');
  assert.equal(await dialog.count(), 0);
  assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record/);
  assert.equal(state.writes, 0);
});

test('T89-01 contradictory detail hides the participant draft until a fresh read', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  await page.locator('app-details-card button').first().click();
  const field = page.locator('#participantFirstName');
  await field.fill('DraftMarker');
  state.priorProjection = 'GetRefTests';
  state.omit = 'rejectionReason';
  state.redacted = true;
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  const retry = page.getByRole('button', { name: 'Retry' });
  await retry.waitFor();
  assert.equal(await field.count(), 0);
  assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record|DraftMarker|example\.invalid/);
  assert.equal(state.writes, 0);
  state.redacted = false;
  state.omit = undefined;
  await retry.click();
  await field.waitFor();
  assert.equal(await field.inputValue(), 'DraftMarker');
  assert.equal(state.writes, 0);
});

test('T89-04 late contradictory list data hides a retained participant draft', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  await page.locator('app-details-card button').first().click();
  const field = page.locator('#participantFirstName');
  await field.fill('Draft');
  state.priorProjection = 'GetRefTestById';
  state.partialList = true;
  state.redacted = true;
  const gate = Promise.withResolvers();
  t.after(() => gate.resolve());
  await page.route('**/graphql', async route => {
    if (route.request().postDataJSON().operationName === 'GetRefTests') await gate.promise;
    return route.fallback();
  });
  const detail = page.waitForResponse(r => r.url().endsWith('/graphql') &&
    r.request().postDataJSON().operationName === 'GetRefTestById');
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await (await detail).finished();
  const list = page.waitForResponse(r => r.url().endsWith('/graphql') &&
    r.request().postDataJSON().operationName === 'GetRefTests');
  gate.resolve();
  await (await list).finished();
  await page.waitForLoadState('networkidle');
  const retry = page.getByRole('button', { name: 'Retry' });
  await retry.waitFor();
  assert.equal(await field.count(), 0);
  assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record|fixture@example/);
  state.redacted = false;
  state.partialList = false;
  await retry.click();
  await field.waitFor();
  assert.equal(await field.inputValue(), 'Draft');
  assert.equal(state.writes, 0);
});

test('T89-04 partial list field error conceals affected participant', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  await page.locator('app-details-card button').first().click();
  const field = page.locator('#participantFirstName');
  await field.fill('DraftMarker');
  // Return an ordinary matching detail read and independently vary the list projection.
  state.priorProjection = 'GetRefTestById';
  state.partialList = true;
  state.redacted = true;
  state.partialError = true;
  const listRead = page.waitForResponse(r => r.url().endsWith('/graphql') &&
    r.request().postDataJSON().operationName === 'GetRefTests');
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await (await listRead).finished();
  await page.waitForLoadState('networkidle');
  assert.equal(await field.count(), 0, 'Protected draft field should be removed after uncertain list evidence');
  assert.equal(state.writes, 0);
});


for (const [locale, outcome] of [
  ['en', 'new revision'], ['nl', 'other organizer'], ['fr', 'lost grant'], ['de', 'same revision'],
  ['en', 'ineligible status'],
]) {
  const name = outcome === 'new revision' || outcome === 'ineligible status' ? 'T89-06' : outcome === 'same revision' ? 'T89-08' : 'T89-07';
  test(name + ' protected participant recovery with ' + outcome, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details', locale);
    await page.locator('app-cookie-banner button').first().click();
    await page.setViewportSize({ width: 360, height: 740 });
    await page.locator('app-details-card button').first().click();
    const field = page.locator('#participantFirstName');
    await field.fill('DraftMarker');
    state.priorProjection = 'GetRefTests';
    state.omit = 'rejectionReason';
    state.redacted = true;
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const retry = page.locator('app-ref-test-detail button[aria-disabled]').first();
    await retry.waitFor();
    assert.equal(await field.count(), 0);
    assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record|DraftMarker|fixture@example/);
    await page.keyboard.press('Enter');
    assert.equal(state.writes, 0);
    // Let the first retry return another inconclusive result, then recover.
    await page.waitForFunction(() => document.querySelector('app-ref-test-detail button[aria-disabled="false"]'));
    state.redacted = false;
    state.omit = undefined;
    if (outcome === 'new revision') state.revision = '2';
    if (outcome === 'other organizer') state.subject = 'BetaViewer';
    if (outcome === 'lost grant') state.grants = [list];
    if (outcome === 'ineligible status') {
      state.changes = { status: 'IN_PROGRESS' };
      await retry.click();
      await page.getByText('Synthetic Record', { exact: true }).first().waitFor();
      assert.equal(await field.count(), 0);
      assert.equal(await page.getByRole('dialog').count(), 0);
    } else if (outcome === 'new revision' || outcome === 'same revision') {
      await retry.click();
      await field.waitFor();
      assert.equal(await field.inputValue(), 'DraftMarker');
      if (outcome === 'new revision') {
        await page.getByRole('button', { name: 'Discard edits and reload' }).waitFor();
        assert.ok(await page.getByRole('dialog').getByRole('button', { name: 'Save' }).isDisabled());
      }
    } else {
      await transition(page, 'pagehide');
      await transition(page, 'pageshow');
      await page.waitForURL(url => !url.pathname.includes(id));
      assert.equal(await field.count(), 0);
      assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /DraftMarker/);
    }
    assert.equal(state.writes, 0);
  });
}

for (const creating of [true, false]) {
  for (const action of ['refocus', 'erase', 'save', 'partial']) {
    test('preserve chosen title on Tab: ' + action + (creating ? ' creation' : ' configuration'), async t => {
      const { page, state } = creating ? await open(t, '/ref-tests/create', 'en', { editing: true })
        : await openEditor(t, true);
      const field = page.locator('#title-autocomplete-input');
      const save = creating ? page.locator('app-create-ref-tests button[type=submit]')
        : page.getByRole('dialog').locator('button').last();
      if (creating) {
        await page.locator('app-cookie-banner button').first().click();
        const fields = page.locator('app-ref-test-user-list-item input');
        for (const [i, value] of ['Test', 'User', 'test@example.invalid'].entries()) await fields.nth(i).fill(value);
      }
      await page.route('**/graphql', route => {
        const op = route.request().postDataJSON();
        if (op.operationName !== 'GetRefTestTitles') return route.fallback();
        const term = op.variables.where?.value?.contains ?? '';
        const edges = ['Test A', 'Test B'].filter(key => key.includes(term)).map(key => ({
          __typename: 'RefTestTitlesEdge', cursor: key,
          node: { __typename: 'RefTestTitle', id: key, value: key },
        }));
        return route.fulfill({ json: { data: { refTestTitles: {
          __typename: 'RefTestTitlesConnection', edges, totalCount: edges.length,
          pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
        } } } });
      });
      const options = page.locator('#title-autocomplete-options [role=option]');
      await field.fill('Test');
      if (action === 'partial') {
        await options.nth(1).waitFor();
        await field.press('Enter');
        await page.waitForTimeout(500);
        assert.equal(await field.inputValue(), 'Test');
        assert.equal(state.writes, 0);
        return;
      }
      await options.nth(1).click();
      await page.waitForFunction(() => document.getElementById('title-autocomplete-input')?.value === 'Test B');
      await page.waitForTimeout(600);
      if (action !== 'save') {
        await field.blur();
        await field.focus();
        if (action === 'erase') {
          await field.press('ControlOrMeta+a');
          await field.press('Backspace');
          await options.nth(1).waitFor();
        }
        await page.keyboard.press('Tab');
        await page.waitForTimeout(450);
      }
      assert.equal(state.writes, 0);
      if (action === 'erase') {
        assert.equal(await field.inputValue(), '');
        assert.ok(await save.isDisabled());
        if (creating) await page.locator('app-create-ref-tests form').dispatchEvent('submit');
        else await save.dispatchEvent('click');
        await page.waitForTimeout(100);
        assert.equal(state.writes, 0);
      } else {
        assert.equal(await field.inputValue(), 'Test B');
        await field.press('Enter');
        await page.waitForTimeout(400);
        assert.equal(state.writes, 0);
        await Promise.all([
          page.waitForResponse(response => response.request().postData()?.includes('mutation')),
          save.click(),
        ]);
        assert.deepEqual(state.lastInput.title, { id: 'Test B' });
        assert.equal(state.writes, 1);
      }
    });
  }
}

for (const config of [true, false]) {
  for (const mode of ['legacy', 'classified', 'denied', 'removed', 'retired', 'masked core']) {
    test('question refresh recovery ' + mode + (config ? ' configuration' : ' notifications'), { timeout: 20000 }, async t => {
      const { page, state, dialog, save } = await openEditor(t, config);
      const field = dialog.locator(config ? '#maxTimeInMinutes' : '#sendResultsAutomatically');
      if (config) await field.fill('40');
      else await field.check();
      let broken = true;
      const checking = Promise.withResolvers();
      const proceed = Promise.withResolvers();
      t.after(() => proceed.resolve());
      let confirmations = 0;
      await page.route('**/graphql', async route => {
        const op = route.request().postDataJSON();
        if (op.operationName !== 'GetRefTestById' || !broken) return route.fallback();
        if (op.variables.skipQuestions) {
          confirmations++;
          if (mode === 'masked core') {
            state.redacted = true;
            state.omit = 'editRevision';
          }
          checking.resolve();
          await proceed.promise;
          if (mode === 'removed') return route.fulfill({ json: { data: {
            refTest: { __typename: 'RefTestNotFoundError', message: 'Unavailable' },
          } } });
          return route.fallback();
        }
        const errors = [{ message: 'Unavailable', path: ['refTest', 'questions'],
          extensions: mode === 'classified' || mode === 'retired' ? { code: 'QUESTIONS_UNAVAILABLE' } : {} }];
        if (mode === 'denied') errors.push({ message: 'Denied', path: ['refTest'], extensions: { code: 'FORBIDDEN' } });
        const data = mode === 'retired' ? { refTest: {
          __typename: 'RefTest', id, firstName: '***', lastName: '***', email: '***', name: '*** ***',
          isAnonymized: true, rejectionReason: null, editRevision: '3', questions: null,
        } } : null;
        return route.fulfill({ json: { data, errors } });
      });
      await transition(page, 'pagehide');
      await transition(page, 'pageshow');
      if (mode === 'legacy' || mode === 'removed' || mode === 'masked core') {
        await checking.promise;
        await page.waitForTimeout(500);
        assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|fixture@example/);
        proceed.resolve();
      }
      if (mode === 'denied' || mode === 'removed' || mode === 'retired' || mode === 'masked core') {
        await page.waitForURL('**/ref-tests');
        assert.equal(await dialog.count(), 0);
        assert.equal(confirmations, mode === 'removed' || mode === 'masked core' ? 1 : 0);
        assert.equal(state.writes, 0);
        return;
      }
      const retry = dialog.getByRole('alert').getByRole('button');
      await retry.waitFor();
      assert.equal(confirmations, mode === 'legacy' ? 1 : 0);
      assert.ok(await save.isDisabled());
      assert.ok(config ? await field.inputValue() === '40' : await field.isChecked());
      await field.press('Enter');
      assert.equal(state.writes, 0);
      broken = false;
      state.revision = '2';
      await retry.click();
      await save.click({ trial: true });
      assert.equal(state.writes, 0);
      await save.click();
      await dialog.waitFor({ state: 'detached' });
      assert.equal(state.writes, 1);
      assert.equal(state.lastInput.expectedRevision, '2');
      assert.ok(config ? state.lastInput.maxTimeInMinutes === 40 : state.lastInput.sendResultsAutomatically);
    });
  }
}

for (const config of [true, false]) {
  for (const reject of [false, true]) {
    test('late save preserves reopened ' + (config ? 'configuration' : 'notifications') +
      (reject ? ' after error' : ' after success'), async t => {
      const { page, state, dialog, save, opener } = await openEditor(t, config);
      const duration = dialog.locator('#maxTimeInMinutes');
      if (config) await duration.fill('40');
      else await dialog.locator('#sendResultsAutomatically').check();
      const hold = Promise.withResolvers();
      t.after(() => hold.resolve());
      let writes = 0;
      await page.route('**/graphql', async route => {
        if (route.request().postDataJSON().query.startsWith('mutation')) {
          writes++;
          await hold.promise;
        }
        return route.fallback();
      });
      await Promise.all([page.waitForRequest(r => r.postData()?.includes('mutation')), save.click()]);
      if (reject) await page.keyboard.press('Escape');
      else await page.mouse.click(5, 5);
      await dialog.waitFor({ state: 'detached' });
      await page.waitForLoadState('networkidle');
      if (reject) {
        await page.locator('a[href$="/questions"]').first().click();
        await page.waitForURL('**/questions');
        await page.locator('a[href$="/details"]').first().click();
        await page.waitForURL('**/details');
      }
      const earlier = Promise.withResolvers();
      t.after(() => earlier.resolve());
      if (!reject) {
        let first = true;
        await page.route('**/graphql', async route => {
          if (!first || route.request().postDataJSON().operationName !== 'GetRefTestById') return route.fallback();
          first = false;
          await earlier.promise;
          return route.fallback();
        });
      }
      await opener.click();
      await dialog.waitFor();
      await page.waitForTimeout(300);
      const invitations = dialog.locator('#sendInvitationsAutomatically');
      if (config) await duration.fill('46');
      else await invitations.check();
      assert.ok(await save.isDisabled());
      await save.dispatchEvent('click');
      assert.equal(writes, 1);
      state.reject = reject;
      if (!reject) state.changes = config ? { maxTimeInMinutes: 40 } : { sendResultsAutomatically: true };
      const before = state.details;
      hold.resolve();
      await page.waitForTimeout(700);
      if (!reject) assert.ok(state.details > before, 'a read started before acknowledgement cannot reconcile the write');
      earlier.resolve();
      await page.waitForLoadState('networkidle');
      await page.waitForTimeout(600);
      assert.ok(await dialog.isVisible());
      assert.ok(state.details > before);
      assert.ok(config ? await duration.inputValue() === '46' : await invitations.isChecked());
      assert.equal(writes, 1);
      if (config && !reject) {
        assert.ok(await save.isDisabled());
        await dialog.getByRole('alert').waitFor();
      } else {
        await save.click({ trial: true });
        if (!reject) assert.ok(await dialog.locator('#sendResultsAutomatically').isChecked());
      }
    });
  }
}

for (const config of [true, false]) {
  for (const mode of ['retry', 'discard', 'missing', 'legacy']) {
    test('keyboard recovery ' + mode + (config ? ' configuration' : ' notifications'), async t => {
      const { page, state, dialog, opener } = await openEditor(t, config, 'de');
      await page.setViewportSize({ width: 320, height: 580 });
      if (config) await dialog.locator('#maxTimeInMinutes').fill('40');
      else await dialog.locator('#sendResultsAutomatically').check();
      const hold = Promise.withResolvers();
      t.after(() => hold.resolve());
      let waiting = false;
      let recovered = false;
      if (mode === 'discard') {
        state.changes = config ? { maxTimeInMinutes: 45 } : { resultsSent: true };
        state.revision = '2';
      } else {
        await page.route('**/graphql', async route => {
          if (route.request().postDataJSON().operationName !== 'GetRefTestById') return route.fallback();
          if (!waiting) return route.fulfill({ json: { data: null, errors: [{
            message: 'Unavailable', path: ['refTest', 'questions'], extensions: { code: 'QUESTIONS_UNAVAILABLE' },
          }] } });
          await hold.promise;
          if (mode === 'legacy' && !recovered) {
            if (!route.request().postDataJSON().variables.skipQuestions) {
              return route.fulfill({ json: { data: null, errors: [{ message: 'Unavailable', path: ['refTest', 'questions'] }] } });
            }
            await page.waitForTimeout(300);
          }
          if (mode === 'missing') return route.fulfill({ json: { data: {
            refTest: { __typename: 'RefTestNotFoundError', message: 'Unavailable' },
          } } });
          return route.fallback();
        });
      }
      await transition(page, 'pagehide');
      await transition(page, 'pageshow');
      const action = dialog.getByRole('alert').getByRole('button');
      await action.waitFor();
      assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      waiting = true;
      await action.press(mode === 'discard' ? 'Space' : 'Enter');
      await action.waitFor({ state: 'detached' });
      const inside = () => dialog.evaluate(el => el.contains(document.activeElement));
      assert.ok(await inside());
      await page.waitForTimeout(550);
      assert.ok(await inside());
      if (mode === 'missing') {
        hold.resolve();
        await page.waitForURL('**/ref-tests');
        await page.waitForFunction(() => document.activeElement?.matches('h1'));
      } else {
        await page.keyboard.press('Shift+Tab');
        assert.ok(await inside());
        const focused = await page.evaluateHandle(() => document.activeElement);
        hold.resolve();
        if (mode === 'legacy') await action.waitFor();
        await page.waitForTimeout(650);
        assert.ok(await focused.evaluate(el => el === document.activeElement));
        recovered = true;
        await page.keyboard.press('Escape');
        await dialog.waitFor({ state: 'detached' });
        assert.ok(await opener.evaluate(el => el === document.activeElement));
      }
      assert.equal(state.writes, 0);
    });
  }
}

for (const mode of ['equal', 'ascii', 'accent', 'accentUnique', 'missing', 'incomplete', 'ambiguous', 'casePair', 'different', 'stale', 'duration', 'failure']) {
  test('verified proposal reconciliation ' + mode, async t => {
    const { page, state, dialog, save } = await openEditor(t, true);
    const title = dialog.locator('#title-autocomplete-input');
    const duration = dialog.locator('#maxTimeInMinutes');
    await duration.fill('42');
    const proposed = mode.startsWith('accent') ? 'école' : mode === 'ascii' ? 'proposal' : 'Proposal';
    const assigned = mode.startsWith('accent') ? 'École' : 'Proposal';
    await title.fill(proposed);
    await dialog.locator('#title-autocomplete-empty-results').waitFor();
    await title.press('Enter');
    await save.click({ trial: true });
    const hold = Promise.withResolvers();
    t.after(() => hold.resolve());
    let checks = 0;
    await page.route('**/graphql', async route => {
      const op = route.request().postDataJSON();
      if (op.operationName === 'GetRefTestTitles' && op.variables.where?.value?.eq) {
        return route.fulfill({ json: { data: { refTestTitles: {
          __typename: 'RefTestTitlesConnection', totalCount: 1,
          edges: [{ __typename: 'RefTestTitlesEdge', cursor: assigned,
            node: { __typename: 'RefTestTitle', id: assigned, value: assigned } }],
          pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
        } } } });
      }
      if (op.operationName !== 'ResolveTitleMatch') return route.fallback();
      assert.equal(op.variables.value, proposed);
      checks++;
      await hold.promise;
      if (mode === 'failure') return route.fulfill({ json: { errors: [{ message: 'Unavailable' }] } });
      const ids = ['ambiguous', 'casePair'].includes(mode) ? [assigned, 'Other']
        : ['accent', 'missing'].includes(mode) ? [] : [mode === 'different' ? 'Other' : assigned];
      return route.fulfill({ json: { data: { refTestTitles: {
        __typename: 'RefTestTitlesConnection', totalCount: mode === 'incomplete' ? 2 : ids.length,
        edges: ids.map(id => ({ __typename: 'RefTestTitlesEdge', cursor: id,
          node: { __typename: 'RefTestTitle', id, value: mode === 'casePair' && id === 'Other' ? assigned.toLowerCase() : assigned } })),
        pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
      } } } });
    });
    const requested = mode === 'duration' ? undefined : page.waitForRequest(request =>
      request.url().endsWith('/graphql') && request.postDataJSON()?.operationName === 'ResolveTitleMatch');
    state.title = assigned;
    state.revision = '2';
    if (mode === 'duration') state.changes = { maxTimeInMinutes: 45 };
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await page.locator('app-test-info-card').getByText(assigned, { exact: true }).waitFor();
    await requested;
    assert.ok(await save.isDisabled());
    if (mode === 'stale') await title.fill('Replacement');
    hold.resolve();
    await page.waitForLoadState('networkidle');
    assert.equal(state.writes, 0);
    assert.equal(await duration.inputValue(), '42');
    if (mode !== 'duration') assert.equal(checks, 1);
    if (['equal', 'ascii', 'accentUnique'].includes(mode)) {
      await save.click();
      await dialog.waitFor({ state: 'detached' });
      assert.equal(state.writes, 1);
      assert.equal(state.lastInput.maxTimeInMinutes, 42);
      assert.deepEqual(state.lastInput.title, { id: assigned });
      assert.equal(state.lastInput.expectedRevision, '2');
    } else {
      await dialog.getByRole('alert').waitFor();
      assert.ok(await save.isDisabled());
      assert.equal(await title.inputValue(), mode === 'stale' ? 'Replacement' : proposed);
    }
  });
}

for (const tab of ['details', 'questions']) {
  test('retry restores the application-generated record link for ' + tab, async t => {
    const path = '/ref-tests/' + id + '/' + tab;
    const { page, state } = await open(t, path);
    for (let cycle = 0; cycle < 2; cycle++) {
      await interrupt(page, state, 503);
      state.status = 200;
      const before = state.checks;
      await page.locator('main [role=alert] button').first().click();
      await page.waitForURL('**' + path);
      await page.waitForLoadState('networkidle');
      assert.equal(state.checks, before + 1);
      assert.equal(new URL(page.url()).pathname, path);
      assert.equal(state.writes, 0);
    }
  });
}

for (const audit of [false, true]) {
  test('retry restores the record opened via ' + (audit ? 'audit' : 'list'), async t => {
    const { page, state } = await open(t, '/ref-tests');
    await page.locator('app-cookie-banner button').first().click();
    if (audit) {
      state.audit = true;
      await page.goto(new URL('/audit-logs', page.url()).href);
      await page.locator('a[href="/ref-tests/' + id + '"]:visible').first().click();
    } else {
      await page.locator('tr[app-ref-test-table-row]:visible').first().click();
    }
    const path = '/ref-tests/' + id + '/details';
    await page.waitForURL('**' + path);
    await interrupt(page, state, 503);
    state.status = 200;
    await page.locator('main [role=alert] button').first().click();
    await page.waitForURL('**' + path);
    assert.equal(state.writes, 0);
  });
}

for (const missing of ['isAnonymized', 'editRevision', 'email', 'firstName', 'lastName']) {
  test('participant requires fresh detail before save without ' + missing, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details');
    await page.locator('app-cookie-banner button').first().click();
    await page.locator('app-details-card button').first().click();
    const dialog = page.getByRole('dialog');
    const field = dialog.locator('#participantFirstName');
    const save = dialog.locator('button').last();
    await field.fill('Draft');
    await page.waitForFunction(() => !document.querySelector('#participantFirstName')?.disabled);
    const gate = Promise.withResolvers();
    t.after(() => gate.resolve());
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName === 'GetRefTests') await gate.promise;
      return route.fallback();
    });
    state.omit = missing;
    const read = page.waitForResponse(r => r.url().endsWith('/graphql') &&
      r.request().postDataJSON().operationName === 'GetRefTestById');
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    assert.equal(missing in (await (await read).json()).data.refTest, false);
    await dialog.getByRole('button', { name: 'Retry' }).waitFor();
    for (const delay of [600, 900]) {
      await page.clock.runFor(delay);
      assert.ok(await save.isDisabled());
      await field.press('Enter');
      assert.equal(state.writes, 0);
    }
    gate.resolve();
    assert.equal(await field.inputValue(), 'Draft');
    state.omit = undefined;
    await dialog.getByRole('button', { name: 'Retry' }).click();
    await save.click();
    await page.waitForTimeout(100);
    assert.equal(state.writes, 1);
  });
}

for (const creating of [true, false]) {
  test('duplicate title keeps explicit second ID after equivalent input ' + creating, async t => {
    const { page, state } = creating ? await open(t, '/ref-tests/create', 'en', { editing: true })
      : await openEditor(t, true);
    if (creating) {
      await page.locator('app-cookie-banner button').first().click();
      const fields = page.locator('app-ref-test-user-list-item input');
      for (const [i, value] of ['Test', 'User', 'test@example.invalid'].entries()) await fields.nth(i).fill(value);
    } else await page.locator('#maxTimeInMinutes').fill('42');
    const field = page.locator('#title-autocomplete-input');
    const save = creating ? page.locator('app-create-ref-tests button[type=submit]')
      : page.getByRole('dialog').locator('button').last();
    await page.route('**/graphql', route => {
      const op = route.request().postDataJSON();
      if (!['GetRefTestTitles', 'ResolveTitleMatch'].includes(op.operationName)) return route.fallback();
      const edges = ['first', 'second'].map(id => ({
        __typename: 'RefTestTitlesEdge', cursor: id, node: { __typename: 'RefTestTitle', id, value: 'League' },
      }));
      return route.fulfill({ json: { data: { refTestTitles: {
        __typename: 'RefTestTitlesConnection', edges, totalCount: 2,
        pageInfo: { __typename: 'PageInfo', hasNextPage: false, endCursor: null },
      } } } });
    });
    await field.fill('Leag');
    await page.locator('#title-autocomplete-options [role=option]').nth(1).click();
    await field.fill('League ');
    await page.waitForTimeout(500);
    await field.press('Tab');
    await page.waitForTimeout(350);
    await Promise.all([page.waitForResponse(r => r.request().postData()?.includes('mutation')), save.click()]);
    assert.deepEqual(state.lastInput.title, { id: 'second' });
    assert.equal(state.writes, 1);
  });
}

for (const config of [true, false]) {
  for (const outcome of ['success', 'rejected', 'uncertain', ...(config ? ['invalid selection'] : [])]) {
    test('route return holds pending edit ' + config + ' ' + outcome, { timeout: 30000 }, async t => {
      const { page, state, dialog, save, opener } = await openEditor(t, config);
      const change = async () => {
        if (config) await dialog.locator('#maxTimeInMinutes').fill('40');
        else await dialog.locator('#sendResultsAutomatically').check();
      };
      await change();
      const hold = Promise.withResolvers();
      t.after(() => hold.resolve());
      let writes = 0;
      await page.route('**/graphql', async route => {
        if (route.request().postDataJSON().query.startsWith('mutation')) {
          writes++;
          await hold.promise;
          if (outcome === 'invalid selection') return route.fulfill({ json: {
            errors: [{ message: 'Rejected', extensions: { code: 'INVALID_QUESTION_SELECTION' } }],
          } });
          if (outcome === 'uncertain') return route.abort();
        }
        return route.fallback();
      });
      await Promise.all([page.waitForRequest(r => r.postData()?.includes('mutation')), save.click()]);
      await page.keyboard.press('Escape');
      await dialog.waitFor({ state: 'detached' });
      await page.locator('app-ref-test-detail button').first().click();
      await page.waitForURL('**/ref-tests');
      if (config) await page.locator('tr[app-ref-test-table-row]:visible').first().click();
      else await page.goBack();
      await page.waitForURL('**/details');
      if (outcome === 'invalid selection') {
        await page.locator('app-status-info-card button').first().click();
        await dialog.locator('#sendResultsAutomatically').check();
        assert.ok(await save.isDisabled());
        await save.dispatchEvent('click');
        await page.keyboard.press('Escape');
        await dialog.waitFor({ state: 'detached' });
      }
      await opener.click();
      await dialog.waitFor();
      await change();
      await page.waitForTimeout(500);
      assert.ok(await save.isDisabled());
      await save.dispatchEvent('click');
      assert.equal(writes, 1);
      const before = state.details;
      state.reject = outcome === 'rejected';
      hold.resolve();
      await page.waitForLoadState('networkidle');
      if (outcome === 'uncertain') {
        await dialog.getByRole('button', { name: 'Retry' }).waitFor();
        assert.ok(await save.isDisabled());
        await Promise.all([
          page.waitForResponse(r => r.request().postData()?.includes('GetRefTestById')),
          dialog.getByRole('button', { name: 'Retry' }).click(),
        ]);
        await page.waitForLoadState('networkidle');
        assert.ok(await save.isDisabled());
        assert.equal(writes, 1);
        state.revision = '2';
        await dialog.getByRole('button', { name: 'Retry' }).click();
      }
      await save.click({ trial: true });
      assert.ok(state.details > before);
      assert.equal(writes, 1);
    });
  }
}

for (const config of [true, false]) {
  const name = config ? 'T90-01 configuration' : 'T90-02 notifications';
  test(name + ' holds an unknown save across a temporary session failure', { timeout: 90000 }, async t => {
    const { page, state, dialog, save, opener } = await openEditor(t, config);
    let writes = 0;
    await page.route('**/graphql', route => {
      if (!route.request().postDataJSON().query.startsWith('mutation')) return route.fallback();
      writes++;
      return route.abort();
    });
    const field = dialog.locator(config ? '#maxTimeInMinutes' : '#sendResultsAutomatically');
    const change = () => config ? field.fill('40') : field.check();
    await change();
    await save.click();
    await dialog.getByRole('button', { name: 'Retry' }).waitFor();
    assert.equal(writes, 1);
    state.status = 503;
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const retrySession = page.locator('app-home [role=alert]').getByRole('button', { name: 'Retry', exact: true });
    await retrySession.waitFor();
    assert.equal(await dialog.count(), 0);
    state.status = 200;
    await retrySession.click();
    await page.waitForURL('**/details');
    await opener.click();
    await dialog.waitFor();
    await change();
    await page.waitForLoadState('networkidle');
    assert.ok(await save.isDisabled(), 'The same owner still has an unresolved write on this record');
    await save.dispatchEvent('click');
    await page.keyboard.press('Enter');
    assert.equal(writes, 1);
    const retry = dialog.getByRole('button', { name: 'Retry' });
    await retry.click();
    await page.waitForLoadState('networkidle');
    assert.ok(await save.isDisabled());
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'detached' });
    const otherOpener = page.locator(config ? 'app-status-info-card button' : 'app-test-info-card button').first();
    await otherOpener.click();
    await dialog.waitFor();
    if (config) await dialog.locator('#sendResultsAutomatically').check();
    else await dialog.locator('#maxTimeInMinutes').fill('40');
    assert.ok(await save.isDisabled());
    await save.dispatchEvent('click');
    assert.equal(writes, 1);
    state.revision = '2';
    await retry.click();
    await save.click({ trial: true });
    assert.equal(writes, 1, 'Reconciliation never submits another edit');
  });
}


async function pendingReturn(t, path) {
  const { page, state } = await open(t, path, 'en', { publish: true });
  const signIn = Promise.withResolvers();
  await page.route('**/Account/Login*', async route => {
    signIn.resolve(new URL(route.request().url()).searchParams.get('returnUrl'));
    await route.fulfill({ contentType: 'text/html', body: '<main>Sign in</main>' });
  });
  await interrupt(page, state, 503);
  state.status = 401;
  await page.locator('main [role=alert] button').first().click();
  const landing = await signIn.promise;
  await page.waitForURL('**/Account/Login*');
  assert.equal(new URL(landing, page.url()).pathname, '/');
  state.status = 200;
  return { page, state, landing };
}

for (const mode of ['same', 'changed', 'reduced', 'missing', 'cancel', 'replay', 'lost claim', 'old server']) {
  test('full sign-in recovery returns once for the original organizer ' + mode, { timeout: 24000 }, async t => {
    const path = '/ref-tests/' + id + '/details';
    const { page, state, landing } = await pendingReturn(t, path);
    if (mode === 'changed') state.subject = 'BetaViewer';
    if (mode === 'reduced') state.grants = [list];
    if (mode === 'lost claim') state.loseClaim = true;
    if (mode === 'old server') state.legacy = true;
    if (mode === 'missing') await page.evaluate(() => sessionStorage.clear());
    const before = state.details;
    const target = new URL(landing, page.url()).href;
    await page.goto(mode === 'cancel' ? new URL('/', page.url()).href : target);
    if (mode === 'same' || mode === 'replay') {
      await page.waitForURL('**' + path);
      await page.locator('app-ref-test-detail').getByText('Synthetic Record', { exact: false }).first().waitFor();
      await page.waitForLoadState('networkidle');
      assert.equal(state.details, before + 1);
    }
    if (mode === 'cancel' || mode === 'replay') await page.goto(target);
    if (mode !== 'same') {
      await page.waitForLoadState('networkidle');
      assert.equal(new URL(page.url()).pathname, '/');
      assert.equal(state.details, before + Number(mode === 'replay'));
      assert.equal(await page.locator('app-ref-test-detail').count(), 0);
    }
    assert.equal(state.writes, 0);
  });
}

for (const locale of ['en', 'fr', 'nl', 'de']) {
  for (const core of [true, false]) {
    for (const config of [true, false]) {
      test('ineligible editor explains status ' + locale + ' core=' + core + ' config=' + config, async t => {
        const { page, state, dialog } = await openEditor(t, config, locale);
        await page.setViewportSize({ width: 320, height: 600 });
        if (config) await dialog.locator('#maxTimeInMinutes').fill('40');
        else await dialog.locator('#sendResultsAutomatically').check();
        let recovered = false;
        await page.route('**/graphql', async route => {
          const op = route.request().postDataJSON();
          if (op.operationName !== 'GetRefTestById') return route.fallback();
          if (op.variables.skipQuestions || recovered) {
            state.changes = config ? { status: core ? 'IN_PROGRESS' : 'COMPLETED' }
              : { status: 'COMPLETED', invitationSent: true, resultsSent: true };
            state.revision = '2';
            return route.fallback();
          }
          return route.fulfill({ json: { data: null, errors: [{
            message: 'Unavailable', path: ['refTest', 'questions'],
            extensions: core ? {} : { code: 'QUESTIONS_UNAVAILABLE' },
          }] } });
        });
        await transition(page, 'pagehide');
        await transition(page, 'pageshow');
        if (!core) {
          const retry = dialog.getByRole('alert').getByRole('button');
          await retry.waitFor();
          recovered = true;
          await retry.click();
        }
        const notice = dialog.locator('[data-edit-unavailable]');
        await notice.waitFor();
        assert.ok(await notice.evaluate(el => el === document.activeElement));
        const explanation = (await notice.innerText()).trim();
        assert.ok(explanation.length > 0 && !explanation.includes('ref_tests.'));
        assert.ok((await dialog.ariaSnapshot()).includes(explanation));
        for (const width of [320, 1280, 640]) {
          await page.setViewportSize({ width, height: 600 });
          assert.ok(await notice.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
          assert.ok(await dialog.getByRole('button').evaluate(el =>
            el.getBoundingClientRect().right <= innerWidth && el.getBoundingClientRect().left >= 0));
        }
        assert.equal(await dialog.getByRole('button').count(), 1);
        assert.equal(await dialog.getByRole('status').count(), 0);
        await page.keyboard.press('Tab');
        await page.keyboard.press('Enter');
        await dialog.waitFor({ state: 'detached' });
        await page.waitForLoadState('networkidle');
        await page.locator('app-ref-test-detail nav a[aria-current="page"]:focus').waitFor();
        assert.equal(state.writes, 0);
      });
    }
  }
}

test('a core read can restrict one notification field without losing the other edit', async t => {
  const { page, state, dialog, save } = await openEditor(t, false);
  const invitations = dialog.locator('#sendInvitationsAutomatically');
  const results = dialog.locator('#sendResultsAutomatically');
  assert.ok(await invitations.isEnabled());
  await results.check();
  let restored = false;
  await page.route('**/graphql', route => {
    const op = route.request().postDataJSON();
    if (op.operationName !== 'GetRefTestById') return route.fallback();
    if (op.variables.skipQuestions || restored) {
      state.changes = { status: 'IN_PROGRESS', invitationSent: true, resultsSent: false };
      state.revision = '2';
      return route.fallback();
    }
    return route.fulfill({ json: { data: null, errors: [{
      message: 'Unavailable', path: ['refTest', 'questions'], extensions: {},
    }] } });
  });
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  const retry = dialog.getByRole('alert').getByRole('button');
  await retry.waitFor();
  assert.ok(await invitations.isDisabled());
  assert.ok(await results.isEnabled() && await results.isChecked());
  assert.ok(await save.isDisabled());
  restored = true;
  await retry.click();
  await save.click({ trial: true });
  assert.ok(await invitations.isDisabled());
  assert.ok(await results.isEnabled() && await results.isChecked());
  assert.equal(state.writes, 0);
  await save.click();
  await dialog.waitFor({ state: 'detached' });
  assert.equal(state.writes, 1);
  assert.equal(state.lastInput.sendInvitationsAutomatically, undefined);
  assert.equal(state.lastInput.sendResultsAutomatically, true);
  assert.equal(state.lastInput.expectedRevision, '2');
});

for (const config of [true, false]) {
  test('pending eligibility retains the mounted editor ' + config, async t => {
    const { page, state, dialog, save } = await openEditor(t, config);
    const field = dialog.locator(config ? '#title-autocomplete-input' : '#sendResultsAutomatically');
    if (config) await field.fill('Unconfirmed');
    else await field.check();
    const original = await field.elementHandle();
    const held = holdSession(t, state);
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await held.started.promise;
    assert.ok(await original.evaluate(el => el.isConnected));
    assert.equal(await dialog.locator('[data-edit-unavailable]').count(), 0);
    held.release.resolve();
    await field.waitFor();
    await page.waitForLoadState('networkidle');
    assert.ok(await original.evaluate(el => el.isConnected));
    if (config) {
      assert.equal(await field.inputValue(), 'Unconfirmed');
      assert.ok(await save.isDisabled());
    } else assert.ok(await field.isChecked());
    assert.equal(state.writes, 0);
  });
}

for (const creating of [true, false]) {
  for (const match of ['absent', 'unique', 'passive', 'retry', 'retry paging', 'pointer', 'keyboard']) {
    const duplicate = match === 'pointer' || match === 'keyboard';
    const retry = match.startsWith('retry');
    const withPaging = match !== 'retry';
    const unique = retry ? !creating : match === 'unique';
    test('resume interrupted title intent ' + match + ' creation=' + creating, { timeout: 24000 }, async t => {
      const { page, state } = creating ? await open(t, '/ref-tests/create', 'en', { editing: true })
        : await openEditor(t, true);
      if (creating) {
        await page.locator('app-cookie-banner button').first().click();
        const fields = page.locator('app-ref-test-user-list-item input');
        for (const [i, value] of ['Test', 'User', 'test@example.invalid'].entries()) await fields.nth(i).fill(value);
      } else await page.locator('#maxTimeInMinutes').fill('42');
      const field = page.locator('#title-autocomplete-input');
      const save = creating ? page.locator('app-create-ref-tests button[type=submit]')
        : page.getByRole('dialog').locator('button').last();
      const cursors = [];
      let exact = 0;
      const refreshing = Promise.withResolvers();
      const refocused = Promise.withResolvers();
      t.after(() => refocused.resolve());
      const paging = Promise.withResolvers();
      const checking = Promise.withResolvers();
      const release = Promise.withResolvers();
      t.after(() => release.resolve());
      await page.route('**/graphql', async route => {
        const op = route.request().postDataJSON();
        const proof = op.operationName === 'ResolveTitleMatch';
        if (!proof && op.operationName !== 'GetRefTestTitles') return route.fallback();
        const after = op.variables.after ?? null;
        const attempt = proof ? ++exact : cursors.push(after);
        if (duplicate && !proof && attempt === 3) {
          refreshing.resolve();
          await refocused.promise;
        }
        const obsolete = proof ? attempt === 1 : after === 'old';
        if (obsolete) {
          (proof ? checking : paging).resolve();
          await release.promise;
          if (!creating) return route.fulfill({ json: { errors: [{ message: 'Unavailable' }] } });
        }
        if (proof && retry && attempt === 2) {
          return route.fulfill({ json: { errors: [{ message: 'Unavailable' }] } });
        }
        const key = obsolete ? 'obsolete' : attempt === 1 ? 'old' : after ? 'second' : 'fresh';
        const edges = proof && !obsolete && !unique ? [] : [{
          __typename: 'RefTestTitlesEdge', cursor: key,
          node: { __typename: 'RefTestTitle', id: key, value: proof || duplicate ? 'Training' : 'Training ' + key },
        }];
        return route.fulfill({ json: { data: { refTestTitles: {
          __typename: 'RefTestTitlesConnection', edges, totalCount: proof ? edges.length : 2,
          pageInfo: { __typename: 'PageInfo', hasNextPage: withPaging && !proof && !after, endCursor: key },
        } } } });
      });
      await field.fill('Training');
      const option = page.locator('#title-autocomplete-options [role=option]').first();
      await option.waitFor();
      if (withPaging) {
        await option.evaluate(el => el.parentElement.parentElement.dispatchEvent(new Event('scroll')));
        await paging.promise;
      }
      if (duplicate) {
        await transition(page, 'pagehide');
        await transition(page, 'pageshow');
        // Restore focus before the fresh page can trigger a passive blur check.
        await refreshing.promise;
        await field.focus();
        refocused.resolve();
        const options = page.locator('#title-autocomplete-options [role=option]');
        const scroll = () => option.evaluate(el => el.parentElement.parentElement.dispatchEvent(new Event('scroll')));
        await scroll();
        await options.nth(1).waitFor();
        release.resolve();
        await scroll();
        await page.waitForLoadState('networkidle');
        assert.equal(await options.count(), 2);
        assert.deepEqual(cursors, [null, 'old', null, 'fresh']);
        if (match === 'pointer') await options.nth(1).click();
        else {
          await field.press('ArrowDown');
          await field.press('ArrowDown');
          await field.press('Enter');
        }
        await field.fill(' Training ');
        await field.press('Tab');
        assert.equal(state.writes, 0);
        await Promise.all([page.waitForResponse(r => r.request().postData()?.includes('mutation')), save.click()]);
        assert.deepEqual(state.lastInput.title, { id: 'second' });
        assert.equal(exact, 0);
        assert.equal(state.writes, 1);
        return;
      }
      await field.press(match === 'passive' ? 'Tab' : 'Enter');
      await checking.promise;
      await transition(page, 'pagehide');
      if (!creating) release.resolve();
      const freshProof = page.waitForResponse(response => response.url().endsWith('/graphql') &&
        response.request().postDataJSON()?.operationName === 'ResolveTitleMatch' && exact === 2);
      await transition(page, 'pageshow');
      await freshProof;
      if (retry) {
        const error = page.locator('#title-autocomplete-error');
        await error.waitFor();
        assert.ok(await save.isDisabled());
        assert.doesNotMatch(await error.innerText(), /ref_tests\./);
        assert.equal(state.writes, 0);
        await error.getByRole('button').click();
        await page.waitForLoadState('networkidle');
        assert.equal(exact, 3);
      }
      if (match !== 'passive') await save.click({ trial: true });
      release.resolve();
      await page.waitForLoadState('networkidle');
      assert.deepEqual(cursors, withPaging ? [null, 'old', null] : [null]);
      assert.equal(exact, retry ? 3 : 2);
      assert.equal(state.writes, 0);
      if (match === 'passive') {
        assert.ok(await save.isDisabled());
        return;
      }
      await Promise.all([page.waitForResponse(r => r.request().postData()?.includes('mutation')), save.click()]);
      assert.deepEqual(state.lastInput.title, unique ? { id: 'fresh' } : { name: 'Training' });
      if (!creating) assert.equal(state.lastInput.maxTimeInMinutes, 42);
      assert.equal(state.writes, 1);
    });
  }
}

test('T82-01 participant double Save uses the opening revision once', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  await page.locator('app-details-card button').first().click();
  await page.locator('#participantFirstName').fill('Edited');
  const save = page.getByRole('dialog').locator('button').last();
  const write = page.waitForRequest(r => r.url().endsWith('/graphql') &&
    r.postDataJSON().operationName === 'UpdateRefTestDetails');
  await save.evaluate(button => { button.click(); button.click(); });
  const input = (await write).postDataJSON().variables.input;
  await page.getByRole('dialog').waitFor({ state: 'hidden' });
  assert.equal(state.writes, 1);
  assert.equal(input.expectedRevision, '1');
  assert.equal(state.revision, '2');
  await page.reload();
  await page.locator('app-details-card').getByText(/Edited/).first().waitFor();
  assert.equal(state.writes, 1);
});

for (const winnerFirst of [true, false]) {
  test('T82-06 participant conflict requires deliberate reapplication, winner first: ' + winnerFirst, async t => {
    const path = '/ref-tests/' + id + '/details';
    const { page, state } = await open(t, path);
    const winner = await open(t, path, 'en', { organizer: 'SecondOrganizer' });
    for (const editor of [page, winner.page]) {
      await editor.locator('app-cookie-banner button').first().click();
      await editor.locator('app-details-card button').first().click();
    }
    const first = winner.page.getByRole('dialog');
    await first.locator('#participantLastName').fill('Winner');
    const hold = { started: Promise.withResolvers(), release: Promise.withResolvers() };
    t.after(() => hold.release.resolve());
    winner.state.holdParticipant = hold;
    const dialog = page.getByRole('dialog');
    const field = dialog.locator('#participantFirstName');
    const save = dialog.locator('button').last();
    await field.fill('Draft');
    await first.locator('button').last().click();
    await hold.started.promise;
    assert.equal(winner.state.lastInput.expectedRevision, '1');
    assert.equal(winner.state.lastInput.lastName, 'Winner');
    if (winnerFirst) {
      hold.release.resolve();
      await first.waitFor({ state: 'hidden' });
    }
    state.rejectParticipant = true;
    await save.click();
    const reload = dialog.getByRole('button', { name: 'Discard edits and reload' });
    await reload.waitFor();
    hold.release.resolve();
    await first.waitFor({ state: 'hidden' });
    assert.equal(winner.state.writes, 1);
    assert.equal(await field.inputValue(), 'Draft');
    assert.equal(state.lastInput.expectedRevision, '1');
    assert.ok(await save.isDisabled());
    await field.press('Enter');
    await reload.click();
    assert.equal(await field.inputValue(), 'Synthetic');
    assert.equal(await dialog.locator('#participantLastName').inputValue(), 'Winner');
    assert.equal(state.writes, 1);
    state.rejectParticipant = false;
    await field.fill('Reapplied');
    await save.click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(state.lastInput.expectedRevision, '2');
    assert.equal(state.lastInput.lastName, 'Winner');
    assert.equal(state.lastInput.firstName, 'Reapplied');
    assert.equal(state.writes, 2);
  });
}

for (const [locale, omit] of [
  ['en', 'editRevision'], ['nl', 'maxTimeInMinutes'], ['fr', 'numberOfQuestions'],
  ['de', 'sendInvitationsAutomatically'], ['en', 'sendResultsAutomatically'],
  ['en', 'invitationSent'], ['en', 'resultsSent'], ['en', 'title'], ['en', 'delivery'],
]) {
  test('T83 retirement before edit completeness ' + omit, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details', locale);
    await page.locator('app-cookie-banner button').first().click();
    await page.setViewportSize({ width: 360, height: 740 });
    await page.locator('app-details-card button').first().click();
    await page.locator('#participantFirstName').fill('DraftMarker');
    const gate = Promise.withResolvers();
    t.after(() => gate.resolve());
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName === 'GetRefTests') await gate.promise;
      return route.fallback();
    });
    state.priorProjection = 'GetRefTests';
    state.omit = omit;
    state.redacted = true;
    const read = page.waitForResponse(r => r.url().endsWith('/graphql') &&
      r.request().postDataJSON().operationName === 'GetRefTestById');
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const record = (await (await read).json()).data.refTest;
    assert.equal(record.isAnonymized, true);
    assert.equal(omit in record, false);
    await page.waitForFunction(() => !document.querySelector('#participantFirstName') ||
      document.querySelector('[role=dialog] [role=alert] button'));
    assert.equal(await page.locator('#participantFirstName').count(), 0);
    assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record|DraftMarker/);
    await page.waitForURL('**/ref-tests');
    gate.resolve();
    await page.waitForLoadState('networkidle');
    await page.waitForFunction(() => document.activeElement?.tagName === 'H1');
    assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|DraftMarker/);
    assert.equal(await page.getByRole('dialog').count(), 0);
    assert.equal(state.writes, 0);
  });
}

for (const outcome of ['new revision', 'other organizer', 'lost grant']) {
  test('T83 pending participant Retry with ' + outcome, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details');
    await page.locator('app-cookie-banner button').first().click();
    await page.locator('app-details-card button').first().click();
    const field = page.locator('#participantFirstName');
    await field.fill('DraftMarker');
    state.omit = 'editRevision';
    state.priorProjection = 'GetRefTests';
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const dialog = page.getByRole('dialog');
    const retry = dialog.getByRole('button', { name: 'Retry' });
    await retry.waitFor();
    assert.ok(await dialog.locator('button').last().isDisabled());
    const held = Promise.withResolvers();
    const started = Promise.withResolvers();
    t.after(() => held.resolve());
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName === 'GetRefTestById') {
        started.resolve();
        await held.promise;
      }
      return route.fallback();
    });
    state.omit = undefined;
    state.revision = '2';
    await retry.click();
    await started.promise;
    if (outcome === 'new revision') {
      held.resolve();
      await dialog.getByRole('button', { name: 'Discard edits and reload' }).waitFor();
      assert.equal(await field.inputValue(), 'DraftMarker');
      assert.ok(await dialog.locator('button').last().isDisabled());
    } else {
      await transition(page, 'pagehide');
      if (outcome === 'other organizer') state.subject = 'BetaViewer';
      else state.grants = [list, detail];
      await transition(page, 'pageshow');
      await field.waitFor({ state: 'detached' });
      held.resolve();
      await page.waitForLoadState('networkidle');
      assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /DraftMarker/);
      assert.equal(await field.count(), 0);
    }
    assert.equal(state.writes, 0);
  });
}

for (const listFirst of [true, false]) {
  test('T75-01/03/04 incomplete participant read, list first: ' + listFirst, async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + '/details');
    await page.locator('app-cookie-banner button').first().click();
    await page.locator('app-details-card button').first().click();
    const dialog = page.getByRole('dialog');
    const field = dialog.locator('#participantFirstName');
    const save = dialog.locator('button').last();
    await field.fill('DraftMarker');
    await save.click({ trial: true });
    const gate = Promise.withResolvers();
    t.after(() => gate.resolve());
    const held = listFirst ? 'GetRefTestById' : 'GetRefTests';
    const first = listFirst ? 'GetRefTests' : 'GetRefTestById';
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName === held) await gate.promise;
      return route.fallback();
    });
    state.omit = 'isAnonymized';
    const settled = op => page.waitForResponse(r => r.url().endsWith('/graphql') &&
      r.request().postDataJSON().operationName === op);
    const early = settled(first);
    const late = settled(held);
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await (await early).finished();
    if (listFirst) gate.resolve();
    const retry = dialog.getByRole('button', { name: 'Retry' });
    await retry.waitFor();
    for (const delay of [600, 900]) {
      await page.clock.runFor(delay);
      assert.ok(await save.isDisabled());
      await field.press('Enter');
      await save.evaluate(button => {
        button.dispatchEvent(new MouseEvent('click', { bubbles: true }));
        button.dispatchEvent(new MouseEvent('click', { bubbles: true }));
        button.form?.requestSubmit();
      });
      assert.equal(state.writes, 0);
    }
    gate.resolve();
    await (await late).finished();
    await page.waitForLoadState('networkidle');
    assert.equal(await dialog.getByRole('alert').count(), 1);
    assert.equal(await field.inputValue(), 'DraftMarker');
    assert.ok(await save.isDisabled());
    assert.equal(state.writes, 0);
  });
}

test('T75-07 permission loss leaves read-only details and isolates the next record', async t => {
  const { page, state } = await open(t, '/ref-tests/' + id + '/details');
  await page.locator('app-cookie-banner button').first().click();
  await page.locator('app-details-card button').first().click();
  await page.locator('#participantFirstName').fill('DraftMarker');
  await transition(page, 'pagehide');
  state.grants = [list, detail];
  await transition(page, 'pageshow');
  await page.locator('#participantFirstName').waitFor({ state: 'detached' });
  await page.locator('app-details-card').getByText(/Synthetic Record/).waitFor();
  assert.equal(await page.locator('app-details-card button').count(), 0);
  const nextId = Buffer.concat([Buffer.from('RefTest:'), Buffer.alloc(16, 125)]).toString('base64url');
  state.changes = { id: nextId, firstName: 'Second', name: 'Second Record' };
  const nextRead = page.waitForRequest(r => r.url().endsWith('/graphql') &&
    r.postDataJSON().operationName === 'GetRefTestById' && r.postDataJSON().variables.id === nextId);
  await page.goto('https://fixture.invalid/ref-tests/' + nextId + '/details');
  await nextRead;
  await page.locator('app-details-card').getByText(/Second Record/).waitFor();
  assert.equal(await page.locator('app-details-card button').count(), 0);
  assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /DraftMarker|Synthetic Record/);
  assert.equal(state.writes, 0);
});

for (const locale of ['en', 'fr', 'nl', 'de']) {
  test('T84 invalid selection allows correction after a fresh read ' + locale, async t => {
    const { page, state, dialog, save } = await openEditor(t, true, locale);
    const count = dialog.locator('#numberOfQuestions');
    const duration = dialog.locator('#maxTimeInMinutes');
    await duration.fill('45');
    await dialog.locator('[name=questionMode]').last().check();
    await count.fill('5');
    const reads = state.details;
    const inputs = [];
    await page.route('**/graphql', async route => {
      const op = route.request().postDataJSON();
      if (op.operationName === 'UpdateRefTestConfiguration') {
        inputs.push(op.variables.input);
        if (inputs.length === 1) return route.fulfill({ json: {
          errors: [{ message: 'Rejected', path: ['updateRefTestConfiguration'],
            extensions: { code: 'INVALID_QUESTION_SELECTION' } }],
          data: { updateRefTestConfiguration: null },
        } });
      }
      return route.fallback();
    });
    await Promise.all([
      page.waitForResponse(r => r.request().postData()?.includes('GetRefTestById')),
      save.click(),
    ]);
    await page.waitForLoadState('networkidle');
    assert.equal(state.details, reads + 1);
    assert.equal(await duration.inputValue(), '45');
    assert.equal(await count.inputValue(), '5');
    await count.fill('2');
    assert.equal(inputs.length, 1);
    await save.click({ timeout: 3000 });
    await dialog.waitFor({ state: 'hidden' });
    assert.deepEqual(inputs.map(i => [i.numberOfQuestions, i.expectedRevision]), [[5, '1'], [2, '1']]);
    assert.equal(inputs[1].maxTimeInMinutes, 45);
  });
}

for (const failure of ['network failure', 'unavailable questions']) {
  test('T84 one explicit Retry and separate Save after ' + failure, async t => {
    const { page, state, dialog, save } = await openEditor(t, true);
    await dialog.locator('#maxTimeInMinutes').fill('40');
    const held = Promise.withResolvers();
    t.after(() => held.resolve());
    let broken = true;
    let reads = 0;
    let writes = 0;
    await page.route('**/graphql', async route => {
      const op = route.request().postDataJSON();
      if (op.operationName === 'UpdateRefTestConfiguration' && ++writes === 1) {
        return route.fulfill({ json: { errors: [{ message: 'Rejected', path: ['updateRefTestConfiguration'],
          extensions: { code: 'INVALID_QUESTION_SELECTION' } }] } });
      }
      if (op.operationName === 'GetRefTestById') {
        reads++;
        if (broken) {
          // The global transport retries ordinary reads up to three times on a 503.
          if (failure === 'network failure') return route.fulfill({ status: 503, json: {} });
          return route.fulfill({ json: { errors: [{ message: 'Unavailable',
            path: ['refTest', 'questions'], extensions: { code: 'QUESTIONS_UNAVAILABLE' } }] } });
        }
        await held.promise;
      }
      return route.fallback();
    });
    await save.click();
    const retry = dialog.getByRole('button', { name: 'Retry' });
    await retry.waitFor({ timeout: 12000 });
    broken = false;
    const attempts = reads;
    assert.equal(attempts, failure === 'network failure' ? 4 : 1);
    assert.ok(await save.isDisabled());
    await Promise.all([
      page.waitForRequest(r => r.postData()?.includes('GetRefTestById')),
      retry.evaluate(button => { button.click(); button.click(); }),
    ]);
    assert.ok(await save.isDisabled());
    held.resolve();
    await save.click({ trial: true });
    assert.equal(reads, attempts + 1);
    assert.equal(writes, 1);
    await save.click();
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(writes, 2);
    assert.equal(state.lastInput.expectedRevision, '1');
  });
}

for (const retire of [true, false]) {
  test('T84 late rejection after ' + (retire ? 'retirement' : 'account change'), async t => {
    const { page, state, dialog, save } = await openEditor(t, true);
    await dialog.locator('#maxTimeInMinutes').fill('45');
    const pending = Promise.withResolvers();
    t.after(() => pending.resolve());
    let writes = 0;
    await page.route('**/graphql', async route => {
      if (route.request().postDataJSON().operationName !== 'UpdateRefTestConfiguration') return route.fallback();
      writes++;
      await pending.promise;
      return route.fulfill({ json: { errors: [{ message: 'Rejected',
        extensions: { code: 'INVALID_QUESTION_SELECTION' } }] } });
    });
    await Promise.all([page.waitForRequest(r => r.postData()?.includes('mutation')), save.click()]);
    if (retire) state.redacted = true;
    else state.subject = 'BetaViewer';
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    await page.waitForURL(retire ? '**/ref-tests' : '**/');
    await dialog.waitFor({ state: 'detached' });
    const before = state.details;
    pending.resolve();
    await page.waitForLoadState('networkidle');
    assert.equal(state.details, before);
    assert.equal(writes, 1);
    assert.doesNotMatch(await page.locator('body').innerText(), /Synthetic Record|Choose 1 to 200/);
  });
}

for (const mode of ['original', 'copy', 'lost cancellation response']) {
    test('T91-01/06 neutral return cancels a copied sign-in attempt: ' + mode, { timeout: 90000 }, async t => {
    const path = '/ref-tests/' + id + '/questions';
    const original = await pendingReturn(t, path);
    const copy = await open(t);
    const stored = await original.page.evaluate(() => sessionStorage.getItem('organizer-return'));
    assert.ok(stored);
    await copy.page.evaluate(value => sessionStorage.setItem('organizer-return', value), stored);
    const claims = new Set();
    original.state.claims = copy.state.claims = claims;
    const receipts = new Set();
    original.state.canceled = copy.state.canceled = receipts;
    const canceling = mode === 'copy' ? copy : original;
    const returning = mode === 'copy' ? original : copy;
    canceling.state.signedOut = true;
    canceling.state.loseCancellation = mode === 'lost cancellation response';
    const before = original.state.details + copy.state.details;
    const target = new URL(original.landing, original.page.url()).href;
    await canceling.page.goto(new URL('/', canceling.page.url()).href);
    await canceling.page.waitForLoadState('networkidle');
    assert.equal(new URL(canceling.page.url()).pathname, '/');
    const [completion] = await Promise.all([
      returning.page.waitForResponse('**/Account/CompleteReturn'),
      returning.page.goto(target),
    ]);
    assert.equal((await completion.json()).accepted, false, 'The same attempt cannot complete after cancellation');
    await returning.page.waitForLoadState('networkidle');
    assert.equal(new URL(returning.page.url()).pathname, '/');
    assert.equal(receipts.size, 1);
    assert.equal(original.state.details + copy.state.details, before);
    assert.equal(original.state.writes + copy.state.writes, 0);
  });
}

test('T91-06 leaving the callback before its session settles cancels the shared return', { timeout: 90000 }, async t => {
  const original = await pendingReturn(t, '/ref-tests/' + id + '/questions');
  const copy = await open(t);
  const stored = await original.page.evaluate(() => sessionStorage.getItem('organizer-return'));
  assert.ok(stored);
  await copy.page.evaluate(value => sessionStorage.setItem('organizer-return', value), stored);
  original.state.claims = copy.state.claims = new Set();
  original.state.canceled = copy.state.canceled = new Set();
  const canceled = Promise.withResolvers();
  original.state.cancelObserved = canceled;
  const session = holdSession(t, original.state);
  const callback = new URL(original.landing, original.page.url()).href;
  await original.page.goto(callback, { waitUntil: 'domcontentloaded' });
  await session.started.promise;
  original.state.signedOut = true;
  // Observe the departure handler while the intercepted session request is still held.
  await Promise.all([
    original.page.waitForRequest('**/Account/CancelReturn'),
    transition(original.page, 'pagehide'),
  ]);
  assert.equal(await canceled.promise, true);
  await original.page.goto(new URL('/', original.page.url()).href);
  session.release.resolve();

  const [completion] = await Promise.all([
    copy.page.waitForResponse('**/Account/CompleteReturn'),
    copy.page.goto(callback),
  ]);
  assert.equal((await completion.json()).accepted, false);
  await copy.page.waitForLoadState('networkidle');
  assert.equal(new URL(copy.page.url()).pathname, '/');
  assert.equal(copy.state.details, 0);
  assert.equal(original.state.writes + copy.state.writes, 0);
});


const legacyId = 'fbfbfbfb-fbfb-fbfb-fbfb-fbfbfbfbfbfb';
for (const order of ['original', 'copy', 'simultaneous']) {
  test('T85 one return across windows ' + order, { timeout: 45000 }, async t => {
    const path = '/ref-tests/' + id + '/questions';
    const simultaneous = order === 'simultaneous';
    const original = await pendingReturn(t, path);
    const copy = await open(t);
    const stored = await original.page.evaluate(() => sessionStorage.getItem('organizer-return'));
    assert.ok(stored);
    await copy.page.evaluate(value => sessionStorage.setItem('organizer-return', value), stored);
    const claims = new Set();
    original.state.claims = copy.state.claims = claims;
    const before = original.state.details + copy.state.details;
    const target = new URL(original.landing, original.page.url()).href;
    const settle = async ({ page }) => {
      // Home mounts while the claim is still pending. Wait for the settled winner
      // or the authenticated Home controls before counting destinations and reads.
      const [response] = await Promise.all([
        page.waitForResponse('**/Account/CompleteReturn'),
        page.goto(target),
      ]);
      if ((await response.json()).accepted) {
        await page.waitForURL('**' + path);
        await page.locator('app-ref-test-detail').getByText('Synthetic Record', { exact: false }).first().waitFor();
      } else {
        await page.locator('app-home a[href="/ref-tests/create"]').waitFor();
      }
      await page.waitForLoadState('networkidle');
    };
    const tabs = order === 'copy' ? [copy, original] : [original, copy];
    if (simultaneous) await Promise.all(tabs.map(settle));
    else for (const tab of tabs) await settle(tab);
    const paths = tabs.map(tab => new URL(tab.page.url()).pathname);
    assert.deepEqual(simultaneous ? paths.sort().reverse() : paths, [path, '/']);
    assert.equal(original.state.details + copy.state.details, before + 1);
    assert.equal(original.state.writes + copy.state.writes, 0);
    assert.equal(claims.size, 1);
  });
}

for (const tab of ['', '/details', '/questions']) {
  test('T86 one canonical read' + (tab || '/default'), async t => {
    const { page, state } = await open(t, '/ref-tests/' + id + tab);
    assert.deepEqual(state.detailIds, [id]);
    assert.equal(new URL(page.url()).pathname, '/ref-tests/' + id + (tab || '/details'));
    await page.locator('app-ref-test-detail').getByText('Synthetic Record', { exact: false }).first().waitFor();
    assert.equal(state.writes, 0);
  });
}

test('T86 invalid node types and malformed IDs never start detail reads', async t => {
  const { page, state } = await open(t);
  for (const invalid of [legacyId, legacyId.toUpperCase(), 'invalid', 'a'.repeat(32), id.slice(1), id + '=']) {
    await page.goto('https://fixture.invalid/ref-tests/' + invalid + '/questions');
    await page.locator('app-home a[href="/ref-tests/create"]').waitFor();
    assert.equal(state.details, 0);
  }
  assert.equal(state.writes, 0);
});

test('T86 restores the application tab only once', async t => {
  const path = '/ref-tests/' + id + '/questions';
  const { page, state, landing } = await pendingReturn(t, path);
  const before = state.detailIds.length;
  assert.deepEqual(state.detailIds, [id]);
  const target = new URL(landing, page.url()).href;
  await page.goto(target);
  await page.waitForURL('**' + path);
  await page.locator('app-ref-test-detail').getByText('Synthetic Record', { exact: false }).first().waitFor();
  assert.deepEqual(state.detailIds.slice(before), [id]);
  await page.goto(target);
  await page.locator('app-home a[href="/ref-tests/create"]').waitFor();
  assert.equal(state.details, before + 1);
  assert.equal(state.writes, 0);
});

test('T86 Back and Forward cross one normalized history entry', async t => {
  const { page, state } = await open(t);
  await page.goto('https://fixture.invalid/ref-tests/' + id + '/details?discard=1#discard');
  const canonical = 'https://fixture.invalid/ref-tests/' + id + '/details';
  await page.waitForURL(canonical);
  await page.locator('app-details-card').waitFor();
  await page.goBack();
  await page.waitForURL('**/ref-tests');
  await page.goForward();
  await page.waitForURL(canonical);
  await page.locator('app-details-card').waitFor();
  assert.deepEqual(state.detailIds, [id, id]);
  assert.equal(state.writes, 0);
});

test('T86 reopening the application link preserves pending and retired state', async t => {
  const { page, state, dialog, save, opener } = await openEditor(t, true);
  await dialog.locator('#maxTimeInMinutes').fill('40');
  const held = Promise.withResolvers();
  t.after(() => held.resolve());
  let writes = 0;
  await page.route('**/graphql', async route => {
    if (route.request().postDataJSON().operationName === 'UpdateRefTestConfiguration') {
      writes++;
      await held.promise;
    }
    return route.fallback();
  });
  const reopen = () => page.evaluate(path => {
    history.pushState({}, '', path);
    window.dispatchEvent(new PopStateEvent('popstate'));
  }, '/ref-tests/' + id + '/details');

  await Promise.all([page.waitForRequest(r => r.postData()?.includes('mutation')), save.click()]);
  await page.keyboard.press('Escape');
  await dialog.waitFor({ state: 'detached' });
  await page.locator('app-ref-test-detail button').first().click();
  await page.waitForURL('**/ref-tests');
  await reopen();
  await page.waitForURL('**/ref-tests/' + id + '/details');
  await opener.click();
  await dialog.locator('#maxTimeInMinutes').fill('41');
  assert.ok(await save.isDisabled());
  await save.dispatchEvent('click');
  state.redacted = true;
  await transition(page, 'pagehide');
  await transition(page, 'pageshow');
  await page.waitForURL('**/ref-tests');
  held.resolve();
  await page.waitForLoadState('networkidle');
  await reopen();
  await page.waitForLoadState('networkidle');
  assert.equal(await dialog.count(), 0);
  assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /Synthetic Record/);
  assert.ok(state.detailIds.every(value => value === id));
  assert.equal(writes, 1);
});

for (const locale of ['en', 'fr', 'nl', 'de']) {
  test('T87 keyboard recovery and one allowed change in ' + locale, async t => {
    const { page, state, dialog, save } = await openEditor(t, false, locale);
    assert.ok(await save.isDisabled());
    await save.dispatchEvent('click');
    const invitations = locale === 'en' || locale === 'de';
    const allowed = invitations ? 'sendInvitationsAutomatically' : 'sendResultsAutomatically';
    const restricted = invitations ? 'sendResultsAutomatically' : 'sendInvitationsAutomatically';
    await dialog.locator('#' + allowed).press('Space');
    state.omit = 'editRevision';
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const retry = dialog.getByRole('alert').getByRole('button');
    await retry.waitFor();
    assert.ok(await save.isDisabled());
    assert.doesNotMatch(await dialog.innerText(), /ref_tests\./);
    state.omit = undefined;
    state.changes = invitations ? { resultsSent: true } : { invitationSent: true };
    state.revision = '2';
    await retry.press('Enter');
    await retry.waitFor({ state: 'hidden' });
    await save.click({ trial: true });
    assert.ok(await dialog.locator('#' + restricted).isDisabled());
    for (const [width, height] of [[320, 215], [1280, 640]]) {
      await page.setViewportSize({ width, height });
      const field = dialog.locator('#' + allowed);
      for (const control of [field, save]) {
        await control.focus();
        await control.scrollIntoViewIfNeeded();
        assert.ok(await control.evaluate(el => {
          const rect = el.getBoundingClientRect();
          return document.activeElement === el && el.scrollWidth <= el.clientWidth + 1 &&
            el.contains(document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2));
        }));
      }
      assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
    }
    assert.equal(state.writes, 0);
    await save.press('Enter');
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(state.writes, 1);
    assert.deepEqual(state.lastInput, { id, expectedRevision: '2', [allowed]: true });
  });
}

for (const restricted of ['resultsSent', 'invitationSent']) {
  test('T87 dirty restriction requires review for ' + restricted, async t => {
    const { page, state, dialog, save } = await openEditor(t, false);
    await dialog.locator('#sendInvitationsAutomatically').check();
    await dialog.locator('#sendResultsAutomatically').check();
    await refreshEditor(page, state, { [restricted]: true });
    await dialog.getByRole('alert').getByRole('button').waitFor();
    assert.ok(await save.isDisabled());
    await save.dispatchEvent('click');
    assert.equal(state.writes, 0);
  });
}

for (const config of [false, true]) {
  test('T80 repeated question failures keep one read per Retry config=' + config, async t => {
    const { page, state, dialog, save } = await openEditor(t, config);
    const field = dialog.locator(config ? '#maxTimeInMinutes' : '#sendResultsAutomatically');
    if (config) await field.fill('40');
    else await field.check();
    let reads = 0;
    await page.route('**/graphql', route => {
      if (route.request().postDataJSON().operationName !== 'GetRefTestById') return route.fallback();
      if (++reads > 2) return route.fallback();
      return route.fulfill({ json: { data: null, errors: [{
        message: 'Temporary', path: ['refTest', 'questions'], extensions: { code: 'QUESTIONS_UNAVAILABLE' },
      }] } });
    });
    await transition(page, 'pagehide');
    await transition(page, 'pageshow');
    const retry = dialog.getByRole('alert').getByRole('button');
    for (const count of [1, 2]) {
      await retry.waitFor();
      assert.equal(reads, count);
      assert.ok(await save.isDisabled());
      await Promise.all([
        page.waitForResponse(r => r.request().postData()?.includes('GetRefTestById')),
        retry.evaluate(button => { button.click(); button.click(); }),
      ]);
    }
    await save.click({ trial: true });
    assert.equal(reads, 3);
    assert.ok(config ? await field.inputValue() === '40' : await field.isChecked());
    assert.equal(state.writes, 0);
  });
}

/**
 * Run npm run build, then npm run check:reflow. Set CHROMIUM_PATH to an installed
 * browser or run npx playwright-core install chromium. jsdom cannot measure layout.
 */
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, before, test } from 'node:test';
import { chromium } from 'playwright-core';

const root = join(import.meta.dirname, '../dist/RefTestManagement.Ui/browser');
const index = join(root, 'index.html');
const recordId = 'UmVmVGVzdDr7-_v7-_v7-_v7-_v7-_v7';
let browser;

before(async () => {
  assert.ok(existsSync(index), 'Build the UI before checking reflow');
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
});
after(() => browser?.close());

async function render(t, locale, path, { status = 'COMPLETED', permissions = [] } = {}) {
  const page = await browser.newPage({
    locale, viewport: { width: 320, height: 606 }, serviceWorkers: 'block', hasTouch: true,
  });
  t.after(() => page.close());
  page.setDefaultTimeout(5000);
  const organizer = path.startsWith('/ref-tests');
  const node = {
    __typename: 'RefTest', id: recordId, editRevision: '1', title: null, firstName: 'Test', lastName: 'Fixture',
    name: 'Test Fixture', email: 'test@example.invalid', status, isAnonymized: false,
    invitationSent: true, resultsSent: true, sendInvitationsAutomatically: true, sendResultsAutomatically: true,
    delivery: { __typename: 'DeliveryState', invitation: 'accepted', result: 'queued' },
    createdAt: '2026-01-01', numberOfQuestions: 2, maxTimeInMinutes: 45, scheduledAt: null,
    startedAt: null, completedAt: null, questionScore: 2, answerScore: 2, questionTotal: 2,
    answerTotal: 2, percentage: 100, language: locale, rejectionReason: null,
  };
  // Serve the production bundle and synthetic read responses without a backend.
  await page.route('**/*', (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.origin !== 'http://localhost') return route.abort();
    if (request.isNavigationRequest()) return route.fulfill({ path: index });
    switch (url.pathname) {
      case '/Account/IsAuthenticated':
        return route.fulfill({ json: organizer });
      case '/Account/Session':
        return route.fulfill({ json: { user: { name: 'Fixture', sub: 'test' },
          permissions: ['ref-tests:create', 'ref-tests:view-list', 'ref-tests:view-detail', ...permissions] } });
      case '/Account/User':
        return route.fulfill({ json: { name: 'Fixture', sub: 'test' } });
      case '/Account/Permissions':
        return route.fulfill({ json: ['ref-tests:create', 'ref-tests:view-list', 'ref-tests:view-detail', ...permissions] });
      case '/graphql':
        return route.fulfill({ json: { data: {
          identityProvider: 'Keycloak',
          scoreConfiguration: { passingPercentage: 70 },
          refTest: { ...node, selectedAnswerIds: [], questions: [], anonymizedAt: null },
          refTests: {
            edges: [{ cursor: 'one', node }], totalCount: 1,
            pageInfo: { hasNextPage: false, endCursor: 'one' },
          },
          enabledLanguages: ['en', 'nl', 'de', 'fr'],
          privacyNotice: {
            controllerName: 'Fixture', controllerAddress: 'Test', contactEmail: 'test@example.invalid',
            noticeVersion: '1', noticeEffectiveDate: '2026-01-01', retentionYears: 1,
          },
          refTestTitles: { edges: [], totalCount: 0, pageInfo: { hasNextPage: false } },
        } } });
      default: {
        const file = join(root, url.pathname);
        return existsSync(file) ? route.fulfill({ path: file }) : route.abort();
      }
    }
  });
  await page.goto('http://localhost' + path);
  return page;
}

async function checkWidth(page, target) {
  await target.waitFor();
  await page.evaluate(() => document.fonts.ready);
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  assert.equal(overflow, 0, 'document overflow in CSS pixels at ' + page.viewportSize().width + 'px');
  assert.ok(await target.evaluate(el => el.scrollWidth <= el.clientWidth), 'text must fit its box');
}

for (const locale of ['nl', 'de']) {
  const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));

  test(locale + ' specific questions and import action fit at 320px', async (t) => {
    const page = await render(t, locale, '/ref-tests/create');
    const questions = text.ref_tests.create.form.specific_question_numbers;
    const heading = page.getByRole('heading', { name: questions.label, exact: true });
    await checkWidth(page, heading);
    // The participant import button has the same translated name and precedes this one.
    const action = page.getByRole('button', { name: questions.import, exact: true }).last();
    await checkWidth(page, action);
    const box = await action.boundingBox();
    assert.ok(box && box.x >= 0 && box.x + box.width <= 320);
    await action.press('Enter');
    await page.getByRole('textbox', { name: questions.import_label }).waitFor();
  });

  if (locale === 'nl') {
    test('Dutch controller heading fits at 320px', async (t) => {
      const page = await render(t, locale, '/privacy');
      await checkWidth(page, page.getByRole('heading', { name: text.privacy.controller.title }));
    });
  } else {
    test('German creation card fits at 320px', async (t) => {
      const page = await render(t, locale, '/');
      await checkWidth(page, page.getByText(text.home.about.creation.description, { exact: true }));
    });
  }
}

for (const locale of ['en', 'nl', 'fr', 'de']) {
  const { detail } = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8')).ref_tests;
  for (const [status, permissions, labels] of [
    ['IN_PROGRESS', [], []],
    ['COMPLETED', [], []],
    ['COMPLETED', ['ref-tests:reset'], [detail.reset.reset_button]],
    ['EXPIRED', [], []],
    ['EXPIRED', ['ref-tests:update-details', 'ref-tests:revive'],
      [detail.edit_participant.edit_button, detail.revive.revive_button]],
  ]) {
    test(`${locale} participant card fits for ${status} with ${labels.length} actions`, async (t) => {
      const page = await render(t, locale, '/ref-tests/' + recordId + '/details', { status, permissions });
      await page.locator('app-cookie-banner button').click();
      const card = page.locator('app-details-card');
      const heading = card.getByRole('heading', { name: detail.participant_info, exact: true });
      const buttons = card.getByRole('button');
      for (const width of [320, 1440]) {
        await page.setViewportSize({ width, height: 900 });
        await checkWidth(page, heading);
        assert.deepEqual(await buttons.evaluateAll(items => items.map(b => b.getAttribute('aria-label'))), labels);

        const bounds = await card.boundingBox();
        const details = await card.locator('dl').boundingBox();
        const boxes = [await heading.boundingBox()];
        const actions = await buttons.all();
        for (const button of actions) boxes.push(await button.boundingBox());
        for (const [index, box] of boxes.entries()) {
          assert.ok(box.x >= bounds.x && box.x + box.width <= bounds.x + bounds.width,
            'participant header must fit inside the card');
          assert.ok(box.y + box.height <= details.y, 'header must not cover participant details');
          for (const other of boxes.slice(0, index)) {
            assert.ok(other.x + other.width <= box.x || other.y + other.height <= box.y,
              'heading and actions must not overlap');
          }
        }

        if (!actions.length) continue;
        await actions[0].focus();
        await page.keyboard.press('Shift+Tab');
        for (const button of actions) {
          await page.keyboard.press('Tab');
          assert.ok(await button.evaluate(el => el.matches(':focus-visible') &&
            getComputedStyle(el).outlineStyle !== 'none'), 'action must have visible keyboard focus');
        }
      }
    });
  }

  test(locale + ' policy pages identify the configured sign-in service', async (t) => {
    const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
    for (const [path, body] of [
      ['/privacy', text.privacy.recipients.body], ['/cookies', text.cookies.thirdPartyBody],
    ]) {
      const page = await render(t, locale, path);
      const paragraph = page.getByText(body.replaceAll('{{ provider }}', 'Keycloak'), { exact: true });
      await checkWidth(page, paragraph);
      assert.equal(await page.getByText('Auth0', { exact: false }).count(), 0);
    }
  });

  test(locale + ' mail icons work on narrow screens and desktop without triggering row navigation', async (t) => {
    const page = await render(t, locale, '/ref-tests');
    const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
    for (const width of [320, 1440]) {
      await page.setViewportSize({ width, height: 850 });
      const row = page.locator(width === 320 ? 'app-ref-test-mobile-card:visible' : 'tr[app-ref-test-table-row]:visible');
      const labels = [text.mail_status.invitation.sent, text.mail_status.result.resending];
      for (const name of labels) {
        const button = row.getByRole('button', { name, exact: true });
        await button.waitFor();
        if (width === 320) await button.tap();
        else await button.press('Enter');
        const hint = row.getByText(name, { exact: true });
        await hint.waitFor();
        const box = await hint.boundingBox();
        assert.ok(box && box.x >= 0 && box.x + box.width <= width, 'mail hint must fit');
        await page.keyboard.press('Escape');
        await hint.waitFor({ state: 'hidden' });
        assert.equal(new URL(page.url()).pathname, '/ref-tests');
      }
    }
  });

  test(locale + ' pointer and keyboard can inspect mail hints in rows, cards and details', async (t) => {
    const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
    for (const path of ['/ref-tests', '/ref-tests/' + recordId + '/details']) {
      const page = await render(t, locale, path);
      await page.locator('app-cookie-banner button').click();
      for (const width of [1440, 720, 320]) {
        await page.setViewportSize({ width, height: 850 });
        const area = page.locator(path.endsWith('details') ? 'app-status-info-card:visible' :
          width === 1440 ? 'tr[app-ref-test-table-row]:visible' : 'app-ref-test-mobile-card:visible, tr[app-ref-test-table-row]:visible');
        const label = text.mail_status.result.resending;
        const icon = area.getByRole('button', { name: label, exact: true });
        const hint = area.getByText(label, { exact: true });
        await page.mouse.move(1, 1);
        await icon.hover();
        await hint.waitFor();
        assert.equal(await icon.evaluate(el => el === document.activeElement), false);
        await page.keyboard.press('Escape');
        await hint.waitFor({ state: 'hidden' });
        await page.mouse.move(1, 1);
        await icon.hover();
        await hint.waitFor();
        const box = await hint.boundingBox();
        assert.ok(box && box.x >= 0 && box.x + box.width <= width);
        await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2, { steps: 8 });
        assert.ok(await hint.isVisible());
        await hint.click();
        await icon.hover();
        assert.ok(await hint.isVisible());
        await page.mouse.move(1, 1);
        await hint.waitFor({ state: 'hidden' });
        await icon.focus();
        await hint.waitFor();
        await icon.hover();
        await page.mouse.move(1, 1);
        assert.ok(await hint.isVisible());
        await page.keyboard.press('Escape');
        await hint.waitFor({ state: 'hidden' });
        assert.ok(await icon.evaluate(el => el === document.activeElement));
        await page.keyboard.press('Space');
        await hint.waitFor();
        await page.keyboard.press('Tab');
        await hint.waitFor({ state: 'hidden' });
        assert.equal(new URL(page.url()).pathname, path);
      }
    }
  });

  test(locale + ' randomization checkbox has a translated name and description', async (t) => {
    const page = await render(t, locale, '/ref-tests/create');
    const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
    const copy = text.ref_tests.create.form.random_questions_for_each_user;
    const box = page.getByRole('checkbox', { name: copy.label, exact: true });
    const label = page.getByText(copy.label, { exact: true });
    await checkWidth(page, label);
    assert.equal(await box.count(), 1);
    assert.equal(await box.evaluate(el =>
      document.getElementById(el.getAttribute('aria-describedby'))?.textContent.trim()
    ), copy.description);
    await label.click();
    assert.ok(await box.isChecked());
    await box.press('Space');
    assert.ok(!(await box.isChecked()));
  });

  test(locale + ' footer keeps both policy links in view and keyboard accessible', async (t) => {
    const page = await render(t, locale, '/');
    const { footer } = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
    const region = page.getByRole('contentinfo');
    const privacy = region.getByRole('link', { name: footer.privacy, exact: true });
    const cookies = region.getByRole('link', { name: footer.cookies, exact: true });
    assert.equal(await privacy.getAttribute('href'), '/privacy');
    assert.equal(await cookies.getAttribute('href'), '/cookies');

    // The old no-wrap rule passed at 320px and failed at intermediate phone widths.
    for (const width of [360, 375, 390, 400, 403, 404, 414, 320, 358, 359, 639, 640, 1280]) {
      await page.setViewportSize({ width, height: 606 });
      await checkWidth(page, region);
      const left = await privacy.boundingBox();
      const right = await cookies.boundingBox();
      for (const box of [left, right]) {
        assert.ok(box && box.x >= 0 && box.x + box.width <= width, 'link outside ' + width + 'px');
      }
      assert.ok(
        left.x + left.width <= right.x || left.y + left.height <= right.y,
        'link hit areas must not overlap at ' + width + 'px',
      );
    }

    await page.setViewportSize({ width: 360, height: 606 });
    await privacy.focus();
    await page.keyboard.press('Tab');
    assert.ok(await cookies.evaluate(el => document.activeElement === el));
  });
}

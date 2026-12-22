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
let browser;

before(async () => {
  assert.ok(existsSync(index), 'Build the UI before checking reflow');
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH });
});
after(() => browser?.close());

async function render(t, locale, path) {
  const page = await browser.newPage({
    locale, viewport: { width: 320, height: 606 }, serviceWorkers: 'block',
  });
  t.after(() => page.close());
  page.setDefaultTimeout(5000);
  const organizer = path === '/ref-tests/create';
  // Serve the production bundle and synthetic read responses without a backend.
  await page.route('**/*', (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.origin !== 'http://localhost') return route.abort();
    if (request.isNavigationRequest()) return route.fulfill({ path: index });
    switch (url.pathname) {
      case '/Account/IsAuthenticated':
        return route.fulfill({ json: organizer });
      case '/Account/User':
        return route.fulfill({ json: { name: 'Fixture', sub: 'test' } });
      case '/Account/Permissions':
        return route.fulfill({ json: ['ref-tests:create'] });
      case '/graphql':
        return route.fulfill({ json: { data: {
          identityProvider: 'Keycloak',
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

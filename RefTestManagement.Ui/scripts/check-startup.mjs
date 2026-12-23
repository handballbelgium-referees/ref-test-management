// Production Angular build, with all external requests replaced by local fixtures.
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { after, before, test } from 'node:test';
import { buildManifest } from '../../scripts/startup-assets.mjs';
import { expectations, sample, servingRevision } from '../../scripts/verify-beta.mjs';
import { chromium } from 'playwright-core';

const root = join(import.meta.dirname, '../dist/RefTestManagement.Ui/browser');
const locales = ['en', 'fr', 'nl', 'de'];
let browser;
before(async () => { browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH }); });
after(() => browser?.close());

async function fixture(t, locale, fault, missingScript) {
  const page = await browser.newPage({ locale, serviceWorkers: 'block' });
  page.setDefaultTimeout(7500);
  t.after(() => page.close());
  const state = { broken: true, writes: 0, scriptHits: 0, loads: 0 };
  await page.route('**/*', route => {
    const req = route.request();
    const url = new URL(req.url());
    if (url.origin !== 'https://fixture.invalid') return route.abort();
    const path = url.pathname;
    if (req.isNavigationRequest()) {
      state.loads++;
      return route.fulfill({ path: join(root, 'index.html') });
    }
    if (path === '/' + missingScript) {
      state.scriptHits++;
      if (state.broken) return route.fulfill({ status: 404, body: '' });
    }
    if (path === '/graphql') {
      if (req.postDataJSON().query.startsWith('mutation')) state.writes++;
      return route.fulfill({ json: { data: { enabledLanguages: locales } } });
    }
    if (path === '/Account/IsAuthenticated') return route.fulfill({ status: fault, json: false });
    const file = join(root, path);
    if (!missingScript && state.broken && path.startsWith('/i18n/')) {
      const data = JSON.parse(readFileSync(file, 'utf8'));
      delete data.home.authenticationCheckFailed;
      delete data.home.accessDenied;
      return route.fulfill({ json: data });
    }
    return existsSync(file) ? route.fulfill({ path: file }) : route.abort();
  });
  return { page, state };
}

for (const locale of locales) {
  for (const status of [403, 503]) {
    test(locale + ' partial selected and fallback dictionaries with ' + status, async t => {
      const { page, state } = await fixture(t, locale, status);
      await page.goto('https://fixture.invalid/ref-tests');
      const retry = page.locator('app-root > main button');
      await retry.waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.lang), locale);
      assert.equal(await retry.evaluate(el => el === document.activeElement), true);
      assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /home\.|common\./);
      state.broken = false;
      await page.keyboard.press('Enter');
      await page.locator('app-home [role=alert]').first().waitFor();
      assert.doesNotMatch(await page.locator('body').ariaSnapshot(), /home\.|common\./);
      assert.equal(state.writes, 0);
    });
  }
}

// Use the actual build output rather than guessing a hash or matching minified JS.
for (const locale of locales) {
  test(locale + ' initial Home module outage allows a manual, repeatable recovery', async t => {
    const stats = JSON.parse(readFileSync(join(root, '../browser-stats.json'), 'utf8'));
    const matches = Object.keys(stats.outputs).filter(file => stats.outputs[file].entryPoint === 'src/app/home/home.ts');
    assert.equal(matches.length, 1, 'build with --stats-json');
    const { page, state } = await fixture(t, locale, 200, matches[0]);
    const text = JSON.parse(readFileSync(join(root, 'i18n', locale + '.json'), 'utf8'));
    await page.goto('https://fixture.invalid/');
    for (let attempt = 1; attempt <= 2; attempt++) {
      const button = page.locator('main button');
      await button.waitFor();
      assert.equal(await button.evaluate(el => el === document.activeElement), true);
      assert.equal(await page.locator('main [role=alert]').count(), 1);
      assert.equal(await page.evaluate(() => document.documentElement.lang), locale);
      assert.equal(state.loads, attempt);
      assert.equal(state.scriptHits, attempt);
      if (attempt === 2) state.broken = false;
      await Promise.all([page.waitForEvent('load'), page.keyboard.press('Enter')]);
    }
    await page.locator('app-home').getByRole('heading', { name: text.home.hero.title, exact: true }).waitFor();
    await page.locator('app-home').getByRole('button', { name: text.home.hero.login, exact: true }).waitFor();
    assert.equal(state.loads, 3);
    assert.equal(state.writes, 0);
  });
}

// Resolve the fault independently from the manifest so an omitted entry fails this test.
for (const missing of locales) {
  for (const locale of locales) {
    test(locale + ' startup and both beta probes require the ' + missing + ' locale module', async t => {
      const stats = JSON.parse(readFileSync(join(root, '../browser-stats.json'), 'utf8'));
      const matches = Object.keys(stats.outputs).filter(file =>
        stats.outputs[file].entryPoint === 'node_modules/@angular/common/locales/' + missing + '.js');
      assert.equal(matches.length, 1);
      const read = name => readFileSync(join(root, name));
      const revision = 'a'.repeat(40);
      const candidate = buildManifest(revision, stats, read, read);
      const expected = expectations(JSON.stringify({ PrivacyConfiguration: {
        ControllerName: 'Fixture', ControllerAddress: 'Fixture', ContactEmail: 'fixture@example.invalid',
      } }));
      const { page, state } = await fixture(t, locale, 200, matches[0]);
      const request = async url => {
        const name = new URL(url).pathname.slice(1);
        if (name === 'health/ready') return Response.json({ revision });
        if (name === 'health/live') return new Response(null);
        if (name === 'Account/IsAuthenticated') return Response.json(false);
        if (name === 'graphql') return Response.json({ data: expected });
        if (name === matches[0] && state.broken) return new Response(null, { status: 404 });
        const type = name.endsWith('.html') ? 'text/html' :
          name.endsWith('.js') ? 'text/javascript' : 'application/json';
        return new Response(read(name), { headers: { 'content-type': type } });
      };
      const failure = error => error.message.includes('/' + matches[0] + ' HTTP 404');
      await assert.rejects(sample(candidate, request, expected), failure);
      await assert.rejects(servingRevision(candidate, 12000, request), failure);
      await page.goto('https://fixture.invalid/');
      const retry = page.locator('app-root > main button');
      await retry.waitFor();
      assert.equal(state.scriptHits, 1);
      assert.equal(await page.locator('app-home').count(), 0);
      state.broken = false;
      await sample(candidate, request, expected);
      await servingRevision(candidate, 12000, request);
      await retry.click();
      const text = JSON.parse(read('i18n/' + locale + '.json'));
      await page.getByRole('heading', { name: text.home.hero.title, exact: true }).waitFor();
      assert.equal(state.writes, 0);
    });
  }
}

for (const locale of locales) {
  test(locale + ' requires the timestamped catalog and recovers after repair', async t => {
    const { page, state } = await fixture(t, locale, 200);
    state.broken = false;
    const target = '/i18n/' + locale + '.json';
    const requests = [];
    let repaired = false;
    await page.route('**' + target + '*', route => {
      const { search } = new URL(route.request().url());
      requests.push(search);
      if (search && !repaired) return route.fulfill({ status: 404, body: '' });
      return route.fallback();
    });
    await page.goto('https://fixture.invalid/');
    const retry = page.locator('app-root > main button');
    await retry.waitFor();
    assert.equal(await page.locator('app-home').count(), 0);
    repaired = true;
    await retry.click();
    await page.locator('app-home h1').waitFor();
    assert.equal(await page.evaluate(() => document.documentElement.lang), locale);
    assert.ok(requests.length >= 2);
    for (const search of requests) assert.match(search, /^\?enforceLoading=\d+$/);
    assert.equal(state.writes, 0);
  });
}

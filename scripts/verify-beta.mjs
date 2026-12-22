import { readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';
import { createRequire } from 'node:module';
import { candidateFromEnv, digest, mainScript, startupLocales } from './startup-assets.mjs';

// Node 26 can require erasable TypeScript without inferring the Angular package's module type.
export const { hasMessages, requiredMessages } = createRequire(import.meta.url)(
  '../RefTestManagement.Ui/src/app/services/required-messages.ts',
);

const origin = 'https://reftest-beta.referees-handballbelgium.be';
const query = `query BetaReadiness {
  enabledLanguages identityProvider resultsEmailDelayMinutes scoreConfiguration { passingPercentage }
  privacyNotice { noticeVersion noticeEffectiveDate retentionYears controllerName controllerAddress contactEmail }
}`;

function validDate(date) {
  return typeof date === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(date) &&
    Number.isFinite(Date.parse(date)) && new Date(date).toISOString().slice(0, 10) === date;
}

const rules = {
  identityProvider: value => ['Keycloak', 'Auth0'].includes(value),
  enabledLanguages: values => Array.isArray(values) && values.length === startupLocales.length &&
    startupLocales.every(lang => values.includes(lang)),
  resultsEmailDelayMinutes: value => Number.isSafeInteger(value) && value >= 0,
  passingPercentage: value => Number.isFinite(value) && value >= 0 && value <= 100,
  retentionYears: value => Number.isInteger(value) && value >= 1 && value <= 3,
  noticeEffectiveDate: validDate,
  noticeVersion: nonempty,
  controllerName: nonempty,
  controllerAddress: nonempty,
  contactEmail: value => nonempty(value) && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value),
};

function nonempty(value) {
  return typeof value === 'string' && value.trim().length > 0 && value.trim() === value;
}

function fields(data) {
  const notice = data?.privacyNotice;
  return {
    enabledLanguages: data?.enabledLanguages,
    identityProvider: data?.identityProvider,
    resultsEmailDelayMinutes: data?.resultsEmailDelayMinutes,
    passingPercentage: data?.scoreConfiguration?.passingPercentage,
    retentionYears: notice?.retentionYears,
    noticeEffectiveDate: notice?.noticeEffectiveDate,
    noticeVersion: notice?.noticeVersion,
    controllerName: notice?.controllerName,
    controllerAddress: notice?.controllerAddress,
    contactEmail: notice?.contactEmail,
  };
}

function difference(data, expected) {
  const actual = fields(data);
  const target = fields(expected);
  return Object.keys(rules).find(key => !rules[key](actual[key]) ||
    (key !== 'enabledLanguages' && actual[key] !== target[key]));
}

export function expectations(
  settings = readFileSync(new URL('../RefTestManagement.Api/appsettings.json', import.meta.url), 'utf8'),
  source = readFileSync(new URL('./beta-expected.json', import.meta.url), 'utf8')) {
  let data;
  try {
    data = JSON.parse(source);
  } catch {
    throw new Error('Invalid beta expectations file');
  }
  // Require canonical JSON to reject duplicate keys before they can silently override a value.
  const shape = (obj, keys) => obj && Object.keys(obj).length === keys.length &&
    keys.every(key => Object.hasOwn(obj, key));
  if (source.trim() !== JSON.stringify(data, null, 2) ||
      !shape(data, ['enabledLanguages', 'identityProvider', 'resultsEmailDelayMinutes', 'scoreConfiguration', 'privacyNotice']) ||
      !shape(data.scoreConfiguration, ['passingPercentage']) ||
      !shape(data.privacyNotice, ['noticeVersion', 'noticeEffectiveDate', 'retentionYears'])) {
    throw new Error('Invalid beta expectations schema');
  }

  // Read only the controller details from the validated checkout. Keep policy expectations separate.
  let privacy;
  try {
    privacy = JSON.parse(settings)?.PrivacyConfiguration;
  } catch {
    // JSON parser errors can include excerpts of the settings file.
    throw new Error('Invalid beta API settings file');
  }
  Object.assign(data.privacyNotice, {
    controllerName: privacy?.ControllerName,
    controllerAddress: privacy?.ControllerAddress,
    contactEmail: privacy?.ContactEmail,
  });
  const invalid = difference(data, data);
  if (invalid) throw new Error('Missing or invalid beta expectation for ' + invalid);
  return data;
}

// A sample is read-only. Never print response bodies, redirect targets or exception messages.
export async function sample(candidate, request = fetch, expected = expectations(), budget = 12_000) {
  await probe(request, candidate, budget, expected);
}

export async function servingRevision(candidate, budget, request = fetch) {
  return probe(request, candidate, budget);
}

const previousReleaseKeys = [
  'app.page_title', 'app.title', 'home.hero.title', 'home.hero.login', 'cookieBanner.accept',
  'ref_test.page_title', 'common.retry', 'home.authenticationCheckFailed.title',
  'home.authenticationCheckFailed.description',
];

async function probe(request, candidate, budget, expected) {
  const cancel = new AbortController();
  const { signal } = cancel;
  const deadline = performance.now() + budget;
  const trace = randomUUID().replaceAll('-', '');
  function failure(stage) {
    return new Error('Unhealthy beta sample at ' + stage + ' ' + new Date().toISOString() + ' (trace ' + trace + ')');
  }

  // Each browser stage must fit inside the remaining sample, including body
  // consumption. Bound even an adapter that never settles after cancellation.
  async function read(path, check, body, limit = budget) {
    let stage = path.split('?')[0];
    const end = Math.min(deadline, performance.now() + limit);
    const remaining = end - performance.now();
    if (remaining <= 0) throw failure(stage);
    const expired = Promise.withResolvers();
    const stop = () => expired.reject(new Error());
    const timer = setTimeout(stop, Math.ceil(remaining));
    signal.addEventListener('abort', stop, { once: true });
    async function consume() {
      const response = await request(origin + path, {
        method: body ? 'POST' : 'GET', body, redirect: 'error', signal, cache: 'no-store',
        headers: {
          'cache-control': 'no-cache', traceparent: '00-' + trace + '-' + randomUUID().replaceAll('-', '').slice(0, 16) + '-01',
          ...(body && { 'content-type': 'application/json', origin }),
        },
      });
      signal.throwIfAborted();
      stage += ' HTTP ' + response.status;
      if (response.status !== 200 || response.redirected) throw new Error();
      return check(response, response.headers.get('content-type')?.split(';')[0].trim().toLowerCase());
    }
    try {
      const value = await Promise.race([consume(), expired.promise]);
      if (performance.now() >= end) throw new Error();
      return value;
    } catch {
      throw failure(stage);
    } finally {
      clearTimeout(timer);
      signal.removeEventListener('abort', stop);
    }
  }

  const json = (path, body, limit, valid) => read(path, async (response, type) => {
    if (!['application/json', 'application/graphql-response+json'].includes(type)) throw new Error();
    const data = await response.json();
    if (valid && !valid(data)) throw new Error();
    return data;
  }, body, limit);

  try {
    const ready = await json('/health/ready');
    const revision = ready?.revision;
    const isCandidate = revision === candidate.revision;
    if (expected ? !isCandidate : !/^[a-f0-9]{40}$/.test(revision)) throw failure('/health/ready revision');
    await read('/health/live', async response => {
      if (await response.text() !== '') throw new Error();
    });
    await json('/graphql', JSON.stringify({ query: 'query GetEnabledLanguages { enabledLanguages }' }),
      5000, response => !response?.errors && rules.enabledLanguages(response?.data?.enabledLanguages));
    if (await json('/Account/IsAuthenticated') !== false) throw failure('/Account/IsAuthenticated');

    const index = await read('/index.html', (response, type) => {
      if (type !== 'text/html') throw new Error();
      return response.arrayBuffer();
    });
    const indexHash = digest(new Uint8Array(index));
    if (isCandidate && indexHash !== candidate.indexHash) throw failure('/index.html digest');
    const html = new TextDecoder().decode(index);
    const main = mainScript(html);
    if (!main || !/<app-root\b/i.test(html) || (isCandidate && main !== candidate.main)) {
      throw failure('/index.html shell');
    }
    // Only the validated build supplies the candidate asset names. The previous
    // release may use a different Home chunk and retains its entry-point check.
    const files = isCandidate ? candidate.files : [{ name: main }];
    await Promise.all(files.map(({ name, hash }) => read('/' + name, async (response, type) => {
      if (!['text/javascript', 'application/javascript'].includes(type)) throw new Error();
      const bytes = new Uint8Array(await response.arrayBuffer());
      if (isCandidate) {
        if (digest(bytes) !== hash) throw new Error();
      } else {
        const code = new TextDecoder().decode(bytes).trim();
        if (!code || code.startsWith('<')) throw new Error();
      }
    })));

    // A previous release can predate the language-switch error message.
    const keys = isCandidate ? requiredMessages : previousReleaseKeys;
    await Promise.all(startupLocales.map(async lang => {
      // Match the production translate loader. Keep the earlier build's contract.
      const suffix = isCandidate ? '?enforceLoading=' + Date.now() : '';
      const path = '/i18n/' + lang + '.json' + suffix;
      await json(path, undefined, 10_000, catalog => hasMessages(catalog, keys));
    }));
    if (expected) {
      const response = await json('/graphql', JSON.stringify({ query }));
      if (response?.errors || !response?.data) throw failure('/graphql');
      const mismatch = difference(response.data, expected);
      if (mismatch) throw failure('/graphql field ' + mismatch);
    }
    return { revision, indexHash };
  } finally {
    cancel.abort();
  }
}

export async function verify(probe, wait = sleep, now = () => performance.now()) {
  const deadline = now() + 300_000;
  let consecutive = 0;
  while (consecutive < 3) {
    if (now() >= deadline) throw new Error('Beta readiness timed out');
    try {
      await probe(Math.max(1, Math.min(12_000, Math.ceil(deadline - now()))));
      consecutive++;
    } catch (failure) {
      console.warn(new Date().toISOString(), failure.message);
      consecutive = 0;
    }
    if (now() > deadline) throw new Error('Beta readiness timed out');
    if (consecutive < 3) await wait(Math.min(15_000, deadline - now()));
  }
  console.log('Three successful beta samples. Observing for ten minutes.');
  for (let minute = 1; minute <= 10; minute++) {
    await wait(60_000);
    await probe();
  }
}

if (import.meta.main) {
  const expected = expectations();
  if (process.argv[2] === '--preflight') process.exit(0);
  const candidate = candidateFromEnv(process.env);
  await verify(budget => sample(candidate, fetch, expected, budget));
}

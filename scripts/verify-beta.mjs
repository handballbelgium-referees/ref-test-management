import { readFileSync } from 'node:fs';
import { createHash, randomUUID } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';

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
  enabledLanguages: values => Array.isArray(values) && values.length === 4 &&
    ['en', 'fr', 'de', 'nl'].every(lang => values.includes(lang)),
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
export async function sample(revision, indexHash, request = fetch, expected = expectations()) {
  await probe(request, { revision, indexHash, expected });
}

// During replacement the old healthy revision may still serve requests. The release gate
// always uses sample() and pins both revision and UI digest independently of this check.
export async function servingRevision(request = fetch) {
  return probe(request);
}

async function probe(request, candidate) {
  const signal = AbortSignal.timeout(12_000);
  const trace = randomUUID().replaceAll('-', '');
  let stage;
  async function read(path, body) {
    stage = path;
    const response = await request(origin + path, {
      method: body ? 'POST' : 'GET', body, redirect: 'error', signal,
      headers: {
        'cache-control': 'no-cache', traceparent: '00-' + trace + '-' + randomUUID().replaceAll('-', '').slice(0, 16) + '-01',
        ...(body && { 'content-type': 'application/json', origin }),
      },
    });
    stage += ' HTTP ' + response.status;
    if (response.status !== 200) throw new Error();
    return response;
  }

  async function json(path, body) {
    const response = await read(path, body);
    if (!/^application\/(graphql-response\+)?json(?:;|$)/i.test(response.headers.get('content-type') ?? '')) {
      throw new Error();
    }
    return response.json();
  }

  try {
    const ready = await json('/health/ready');
    if (candidate ? ready?.revision !== candidate.revision : !/^[a-f0-9]{40}$/.test(ready?.revision)) throw new Error();
    if ((await (await read('/health/live')).text()) !== '') throw new Error();
    const languages = await json('/graphql', JSON.stringify({ query: 'query GetEnabledLanguages { enabledLanguages }' }));
    if (languages?.errors || !rules.enabledLanguages(languages?.data?.enabledLanguages)) throw new Error();
    if (!candidate) return ready.revision;
    const { indexHash, expected } = candidate;
    const index = await (await read('/index.html')).arrayBuffer();
    if (createHash('sha256').update(new Uint8Array(index)).digest('hex') !== indexHash) throw new Error();
    if (await json('/Account/IsAuthenticated') !== false) throw new Error();
    const response = await json('/graphql', JSON.stringify({ query }));
    if (response?.errors || !response?.data) throw new Error();
    const mismatch = difference(response.data, expected);
    if (mismatch) {
      stage += ' field ' + mismatch;
      throw new Error();
    }
  } catch {
    throw new Error('Unhealthy beta sample at ' + stage + ' ' + new Date().toISOString() + ' (trace ' + trace + ')');
  }
}

export async function verify(probe, wait = sleep, now = Date.now) {
  const deadline = now() + 300_000;
  let consecutive = 0;
  while (consecutive < 3) {
    if (now() >= deadline) throw new Error('Beta readiness timed out');
    try {
      await probe();
      consecutive++;
    } catch (failure) {
      console.warn(new Date().toISOString(), failure.message);
      consecutive = 0;
    }
    if (now() > deadline) throw new Error('Beta readiness timed out');
    if (consecutive < 3) await wait(15_000);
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
  const { VALIDATED_SHA, INDEX_SHA256 } = process.env;
  if (!/^[a-f0-9]{40}$/.test(VALIDATED_SHA) || !/^[a-f0-9]{64}$/.test(INDEX_SHA256)) {
    throw new Error('Missing validated deployment identifiers');
  }
  await verify(() => sample(VALIDATED_SHA, INDEX_SHA256, fetch, expected));
}

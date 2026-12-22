import { createHash, randomUUID } from 'node:crypto';
import { setTimeout as sleep } from 'node:timers/promises';

const origin = 'https://reftest-beta.referees-handballbelgium.be';
const query = `query BetaReadiness {
  enabledLanguages identityProvider resultsEmailDelayMinutes scoreConfiguration { passingPercentage }
  privacyNotice { noticeVersion noticeEffectiveDate retentionYears controllerName controllerAddress contactEmail }
}`;

function validConfiguration({ data, errors }) {
  const score = data?.scoreConfiguration?.passingPercentage;
  const notice = data?.privacyNotice;
  const languages = data?.enabledLanguages;
  return !errors && Array.isArray(languages) && languages.length === 4 &&
    ['en', 'fr', 'de', 'nl'].every(lang => languages.includes(lang)) &&
    ['Keycloak', 'Auth0'].includes(data.identityProvider) &&
    Number.isInteger(data.resultsEmailDelayMinutes) && data.resultsEmailDelayMinutes >= 0 &&
    Number.isFinite(score) && score >= 0 && score <= 100 &&
    Number.isInteger(notice?.retentionYears) && notice.retentionYears > 0 &&
    Number.isFinite(Date.parse(notice.noticeEffectiveDate)) &&
    [notice.noticeVersion, notice.controllerName, notice.controllerAddress, notice.contactEmail]
      .every(value => typeof value === 'string' && value.trim().length > 0);
}

// A sample is read-only. Never print response bodies, redirect targets or exception messages.
export async function sample(revision, indexHash, request = fetch) {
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

  try {
    const ready = await (await read('/health/ready')).json();
    if (ready?.revision !== revision) throw new Error();
    const index = await (await read('/index.html')).arrayBuffer();
    if (createHash('sha256').update(new Uint8Array(index)).digest('hex') !== indexHash) throw new Error();
    if (await (await read('/Account/IsAuthenticated')).json() !== false) throw new Error();
    if (!validConfiguration(await (await read('/graphql', JSON.stringify({ query }))).json())) throw new Error();
  } catch {
    throw new Error('Unhealthy beta sample at ' + stage + ' (trace ' + trace + ')');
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
  const { VALIDATED_SHA, INDEX_SHA256 } = process.env;
  if (!/^[a-f0-9]{40}$/.test(VALIDATED_SHA) || !/^[a-f0-9]{64}$/.test(INDEX_SHA256)) {
    throw new Error('Missing validated deployment identifiers');
  }
  await verify(() => sample(VALIDATED_SHA, INDEX_SHA256));
}

import { existsSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { servingRevision } from './verify-beta.mjs';

// Monitor the public route from before the package upload through three healthy
// candidate samples. A later recovery cannot erase an interruption.
export async function monitor(candidate, deployed, probe = servingRevision, wait = sleep, now = Date.now, started = () => {}) {
  const deadline = now() + 30 * 60_000;
  let previous;
  let consecutive = 0;
  let failures = 0;
  let postDeployDeadline;
  let first = true;
  while (now() < (postDeployDeadline ?? deadline)) {
    const start = now();
    const uploaded = deployed();
    if (uploaded) postDeployDeadline ??= Math.min(deadline, start + 300_000);
    try {
      const revision = await probe();
      previous ??= revision;
      if (revision !== previous && revision !== candidate) throw new Error();
      consecutive = uploaded && revision === candidate ? consecutive + 1 : 0;
      console.log(new Date(start).toISOString(), revision === candidate ? 'Candidate serving' : 'Previous build serving');
    } catch (error) {
      consecutive = 0;
      failures++;
      // The public probe exposes only the route, status, timestamp and trace.
      console.warn(error.message?.startsWith('Unhealthy beta sample at ') ? error.message : 'Unexpected serving revision');
    }
    if (first) {
      first = false;
      started();
    }
    if (consecutive === 3) return failures === 0;
    await wait(Math.max(0, 10_000 - (now() - start)));
  }
  return false;
}

if (import.meta.main) {
  const { VALIDATED_SHA, RUNNER_TEMP } = process.env;
  if (!/^[a-f0-9]{40}$/.test(VALIDATED_SHA)) throw new Error('Missing revision');
  const marker = name => join(RUNNER_TEMP, 'beta-' + name);
  const passed = await monitor(VALIDATED_SHA, () => existsSync(marker('uploaded')),
    servingRevision, sleep, Date.now, () => writeFileSync(marker('started'), '1'));
  writeFileSync(marker('result'), passed ? 'passed' : 'failed');
}

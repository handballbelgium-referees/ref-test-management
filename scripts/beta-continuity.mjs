import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { servingRevision } from './verify-beta.mjs';

// The upload step writes epoch milliseconds. Use a monotonic clock throughout
// the monitor so a clock correction cannot extend a deployment deadline.
const clock = () => performance.timeOrigin + performance.now();

export async function monitor(candidate, uploadedAt, probe = servingRevision, wait = sleep,
  now = clock, started = () => {}) {
  const beginning = now();
  let deadline = beginning + 30 * 60_000;
  let previous;
  let consecutive = 0;
  let interrupted = false;
  let upload;
  while (now() < deadline) {
    const start = now();
    const marker = uploadedAt();
    if (marker !== undefined) {
      if (!Number.isSafeInteger(marker) || marker < beginning || marker > start ||
          !previous || (upload !== undefined && marker !== upload)) return false;
      upload = marker;
      deadline = Math.min(deadline, upload + 300_000);
    } else if (upload !== undefined) return false;
    if (start >= deadline) return false;
    try {
      const current = await probe(candidate, Math.min(12_000, Math.ceil(deadline - start)));
      if (now() > deadline) return false;
      const isCandidate = current.revision === candidate.revision;
      const expected = isCandidate ? candidate : previous;
      if (expected && (current.revision !== expected.revision || current.indexHash !== expected.indexHash)) {
        throw new Error();
      }
      if (!previous) {
        previous = current;
        started();
      }
      consecutive = upload !== undefined && isCandidate ? consecutive + 1 : 0;
      console.log(new Date(start).toISOString(), isCandidate ? 'Candidate serving' : 'Previous build serving');
    } catch (error) {
      console.warn(error.message?.startsWith('Unhealthy beta sample at ') ? error.message : 'Unexpected serving revision');
      if (!previous) return false;
      consecutive = 0;
      interrupted = true;
    }
    if (consecutive === 3) return !interrupted && now() <= deadline;
    await wait(Math.max(0, Math.min(start + 10_000, deadline) - now()));
  }
  return false;
}

if (import.meta.main) {
  const { VALIDATED_SHA: revision, INDEX_SHA256: indexHash, RUNNER_TEMP } = process.env;
  if (!/^[a-f0-9]{40}$/.test(revision) || !/^[a-f0-9]{64}$/.test(indexHash)) {
    throw new Error('Missing validated deployment identifiers');
  }
  const marker = name => join(RUNNER_TEMP, 'beta-' + name);
  const uploadedAt = () => existsSync(marker('uploaded'))
    ? Number(readFileSync(marker('uploaded'), 'utf8').trim()) : undefined;
  const passed = await monitor({ revision, indexHash }, uploadedAt,
    servingRevision, sleep, clock, () => writeFileSync(marker('started'), '1'));
  writeFileSync(marker('result'), passed ? 'passed' : 'failed');
}

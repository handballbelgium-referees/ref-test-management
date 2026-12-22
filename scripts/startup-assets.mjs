import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

const mainName = /^main[-.][\w-]+\.js$/;
const chunkName = /^chunk[-.][\w-]+\.js$/;
const hash = /^[a-f0-9]{64}$/;
export const digest = bytes => createHash('sha256').update(bytes).digest('hex');

function requireValid(value) {
  if (!value) throw new Error('Invalid startup manifest');
}

export function mainScript(html) {
  return html.match(/<script\b[^>]*\ssrc=["'](?:\.\/|\/)?(main[-.][\w-]+\.js)["']/i)?.[1];
}

// Trust only the build job output, never a list of URLs supplied by a live server.
export function candidateFromEnv({ VALIDATED_SHA, INDEX_SHA256, STARTUP_ASSETS }) {
  requireValid(typeof STARTUP_ASSETS === 'string' && STARTUP_ASSETS.length <= 16384);
  let candidate;
  try {
    candidate = JSON.parse(STARTUP_ASSETS);
  } catch {
    throw new Error('Invalid startup manifest');
  }
  requireValid(candidate && /^[a-f0-9]{40}$/.test(VALIDATED_SHA) && hash.test(INDEX_SHA256) &&
    candidate.revision === VALIDATED_SHA && candidate.indexHash === INDEX_SHA256 &&
    typeof candidate.main === 'string' && mainName.test(candidate.main) &&
    typeof candidate.home === 'string' && chunkName.test(candidate.home) &&
    Array.isArray(candidate.files) && candidate.files.length <= 64);
  const names = new Set();
  for (const item of candidate.files) {
    requireValid(typeof item?.name === 'string' && item.name.length <= 128 &&
      (item.name === candidate.main || chunkName.test(item.name)) && !names.has(item.name) &&
      typeof item.hash === 'string' && hash.test(item.hash));
    names.add(item.name);
  }
  requireValid(names.has(candidate.main) && names.has(candidate.home));
  return candidate;
}

export function buildManifest(revision, { outputs }, read, published) {
  function verifiedBytes(name) {
    const bytes = read(name);
    if (!bytes.equals(published(name))) throw new Error('Published startup asset differs from the Angular build');
    return bytes;
  }
  const select = entry => {
    const matches = Object.keys(outputs).filter(name => outputs[name].entryPoint === entry);
    requireValid(matches.length === 1);
    return matches[0];
  };
  const main = select('src/main.ts');
  const home = select('src/app/home/home.ts');
  const index = verifiedBytes('index.html');
  requireValid(mainName.test(main) && chunkName.test(home) && mainScript(index.toString()) === main);
  const indexHash = digest(index);
  const names = new Set([main, home]);
  const files = [];
  // Set iteration includes newly discovered dependencies and terminates on cycles.
  for (const name of names) {
    requireValid(names.size <= 64 && (name === main || chunkName.test(name)) &&
      Object.hasOwn(outputs, name) && Array.isArray(outputs[name].imports));
    const bytes = verifiedBytes(name);
    requireValid(bytes.toString().trim() && !bytes.toString().trimStart().startsWith('<'));
    files.push({ name, hash: digest(bytes) });
    for (const entry of outputs[name].imports) {
      if (entry.kind === 'dynamic-import') continue;
      requireValid(entry.kind === 'import-statement' && !entry.external && typeof entry.path === 'string');
      names.add(entry.path);
    }
  }
  const manifest = { revision, indexHash, main, home, files };
  return candidateFromEnv({ VALIDATED_SHA: revision, INDEX_SHA256: indexHash, STARTUP_ASSETS: JSON.stringify(manifest) });
}

if (import.meta.main) {
  const [stats, root] = process.argv.slice(2);
  const manifest = buildManifest(process.env.VALIDATED_SHA, JSON.parse(readFileSync(stats, 'utf8')),
    name => readFileSync(join(dirname(stats), 'browser', name)),
    name => readFileSync(join(root, name)));
  console.log(JSON.stringify(manifest));
}

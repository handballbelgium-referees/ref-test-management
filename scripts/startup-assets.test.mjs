import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import test from 'node:test';
import { buildManifest, candidateFromEnv } from './startup-assets.mjs';

const revision = 'a'.repeat(40);
const digest = value => createHash('sha256').update(value).digest('hex');
function fixture(version = 'one') {
  const main = 'main-' + version + '.js';
  const home = 'chunk-home-' + version + '.js';
  const shared = 'chunk-shared-' + version + '.js';
  const index = '<app-root></app-root><script src="' + main + '"></script>';
  const files = { 'index.html': index, [main]: 'start()', [home]: 'home()', [shared]: 'shared()' };
  const entry = (entryPoint, imports) => ({ entryPoint, imports });
  const outputs = {
    [main]: entry('src/main.ts', [{ path: home, kind: 'dynamic-import' },
      { path: 'chunk-audit.js', kind: 'dynamic-import' }]),
    [home]: entry('src/app/home/home.ts', [{ path: shared, kind: 'import-statement' }]),
    [shared]: { imports: [{ path: main, kind: 'import-statement' }] },
  };
  const locales = {};
  for (const code of ['en', 'fr', 'nl', 'de']) {
    const chunk = 'chunk-' + code + '-' + version + '.js';
    locales[code] = chunk;
    outputs[main].imports.push({ path: chunk, kind: 'dynamic-import' });
    outputs[chunk] = entry('node_modules/@angular/common/locales/' + code + '.js',
      [{ path: shared, kind: 'import-statement' }]);
    files[chunk] = code + '()';
  }
  const read = path => Buffer.from(files[path]);
  const build = (published = read) => buildManifest(revision, { outputs }, read, published);
  return { main, home, shared, locales, outputs, files, build };
}

function read(manifest, text = JSON.stringify(manifest)) {
  return candidateFromEnv({ VALIDATED_SHA: revision, INDEX_SHA256: digest(fixture().files['index.html']),
    STARTUP_ASSETS: text });
}

test('resolves versioned Home and all static dependencies once, including cycles', () => {
  for (const version of ['one', 'two']) {
    const { main, home, shared, locales, files, build } = fixture(version);
    const manifest = build();
    assert.equal(manifest.home, home);
    assert.deepEqual(manifest.locales, locales);
    assert.equal(manifest.main, main);
    assert.deepEqual(manifest.files.map(f => f.name).sort(), [main, home, shared, ...Object.values(locales)].sort());
    for (const { name, hash } of manifest.files) assert.equal(hash, digest(files[name]));
    if (version === 'one') assert.deepEqual(read(manifest), manifest);
  }
});

test('rejects ambiguous entries, missing imports, bad bytes and stale publish output', () => {
  for (const corrupt of [
    f => delete f.outputs[f.locales.nl],
    f => { f.outputs['chunk-extra.js'] = f.outputs[f.locales.en]; },
    f => { f.outputs[f.locales.de].imports[0].external = true; },
    f => delete f.outputs[f.home],
    f => { f.outputs['chunk-other.js'] = f.outputs[f.home]; },
    f => delete f.outputs[f.shared],
    f => delete f.files[f.home],
    f => { f.files[f.main] = '<html>'; },
    f => { f.files[f.home] = ''; },
    f => { f.files['index.html'] = '<script src="main-old.js"></script>'; },
    f => { f.outputs[f.home].imports[0].path = '../bad.js'; },
  ]) {
    const f = fixture();
    corrupt(f);
    assert.throws(f.build);
  }
});

test('requires byte-identical published startup assets', () => {
  const f = fixture();
  for (const mismatch of ['index.html', f.main, f.shared, f.home, ...Object.values(f.locales)]) {
    assert.throws(() => f.build(path => Buffer.from(path === mismatch ? 'other' : f.files[path])), /differs/);
  }
});

test('rejects missing, oversized, foreign, malformed and incomplete deployment inputs', () => {
  const m = fixture().build();
  for (const value of [undefined, '', '{', 'x'.repeat(20000), 'null']) {
    assert.throws(() => read(undefined, value), /startup manifest/);
  }
  for (const change of [
    { revision: 'b'.repeat(40) }, { indexHash: '0'.repeat(64) }, { files: [] },
    { files: m.files.slice(0, 1) }, { files: [...m.files, m.files[0]] },
    { locales: undefined }, { locales: { ...m.locales, en: undefined } },
    { locales: { ...m.locales, fr: m.locales.en } }, { locales: { ...m.locales, nl: m.home } },
    { locales: { ...m.locales, de: 'chunk-missing.js' } }, { locales: { ...m.locales, es: m.main } },
    { files: Array.from({ length: 65 }, (_, i) => ({ name: 'chunk-' + i + '.js', hash: digest('x') })) },
    { home: m.main }, { files: [...m.files, { name: 'chunk-more.js', hash: 'invalid' }] },
    ...['../bad.js', 'https://other.invalid/main-test.js', '/chunk-file.js', 'chunk-x.js?x=1',
      'chunk-x.js#f', 'chunk-%2f.js'].map(name => ({ files: [...m.files, { name, hash: digest('x') }] })),
  ]) assert.throws(() => read({ ...m, ...change }), /startup manifest/);
});

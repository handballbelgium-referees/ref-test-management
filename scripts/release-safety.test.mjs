import assert from 'node:assert/strict';
import { digest } from './startup-assets.mjs';
import { monitor } from './beta-continuity.mjs';
import { expectations, requiredMessages, sample, servingRevision, verify } from './verify-beta.mjs';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import test from 'node:test';
import yaml from 'js-yaml';
import { fileURLToPath } from 'node:url';
import releaseConfig from '../.releaserc.mjs';

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const SCRIPT = join(ROOT, 'scripts/generate-badges.mjs');
const WORKFLOWS = Object.fromEntries(
  [
    'beta-release',
    'stable-release',
    'pr',
    'codeql',
    'copilot-setup-steps',
  ].map((name) => {
    const path = join(ROOT, `.github/workflows/${name}.yml`);
    const source = readFileSync(path, 'utf8');
    return [name, { source, workflow: yaml.load(source) }];
  }),
);

function git(cwd, args) {
  return execFileSync('git', args, { cwd, encoding: 'utf8' }).trim();
}

function remoteGit(remote, args) {
  return execFileSync('git', ['--git-dir', remote, ...args], { encoding: 'utf8' }).trim();
}

function createRepository() {
  const directory = mkdtempSync(join(tmpdir(), 'release-safety-'));
  const remote = join(directory, 'remote.git');
  const repo = join(directory, 'candidate');
  execFileSync('git', ['init', '--bare', '--initial-branch=main', remote], { encoding: 'utf8' });
  execFileSync('git', ['init', '-b', 'main', repo], { encoding: 'utf8' });
  git(repo, ['config', 'core.autocrlf', 'false']);
  git(repo, ['config', 'user.name', 'Release safety test']);
  git(repo, ['config', 'user.email', 'release-safety@example.invalid']);
  mkdirSync(join(repo, 'badges'));
  writeFileSync(join(repo, 'README.md'), 'validated candidate\n');
  writeFileSync(join(repo, 'badges/release.png'), Buffer.from('stable badge'));
  writeFileSync(join(repo, 'badges/pre-release.png'), Buffer.from('old beta badge'));
  git(repo, ['add', '.']);
  git(repo, ['commit', '-m', 'test: validated candidate']);
  const validatedSha = git(repo, ['rev-parse', 'HEAD']);
  git(repo, ['remote', 'add', 'origin', remote]);
  git(repo, ['push', '-u', 'origin', 'main']);
  return { directory, remote, repo, validatedSha };
}

function runBadgePrepare({ repo, validatedSha, outputPath }) {
  return spawnSync(process.execPath, [SCRIPT, '3.2.1-alpha.1', '--publish'], {
    cwd: repo,
    encoding: 'utf8',
    env: {
      ...process.env,
      BADGE_BRANCH: 'main',
      GITHUB_OUTPUT: outputPath,
      VALIDATED_SHA: validatedSha,
    },
  });
}

function remoteBranchSha(remote, branch = 'main') {
  return remoteGit(remote, ['rev-parse', `refs/heads/${branch}`]);
}

test('workflow YAML preserves triggers, read-only fork README sync, and stable deployment ordering', () => {
  const stable = WORKFLOWS['stable-release'].workflow;
  const beta = WORKFLOWS['beta-release'].workflow;
  const pr = WORKFLOWS.pr.workflow;

  assert.ok(Object.hasOwn(stable.on, 'workflow_dispatch'));
  assert.deepEqual(beta.on.push.branches, ['main']);
  assert.deepEqual(pr.on.pull_request.branches, ['main']);
  assert.ok(stable.jobs['deploy-production'].needs.includes('sync-to-main'));
  assert.deepEqual(pr.permissions, { contents: 'read' });
  assert.deepEqual(stable.jobs.release.permissions, { contents: 'read' });
  assert.deepEqual(stable.jobs['deploy-production'].permissions, {
    'id-token': 'write',
    contents: 'read',
    actions: 'read',
  });
  assert.deepEqual(beta.jobs.release.permissions, { contents: 'read' });
  assert.deepEqual(beta.jobs['deploy-testing'].permissions, {
    'id-token': 'write',
    contents: 'read',
    actions: 'read',
  });
  assert.equal(stable.jobs['deploy-production'].environment.name, 'production');
  assert.equal(beta.jobs['deploy-testing'].environment.name, 'testing');
  for (const [workflowEntry, appServiceJob] of [
    [WORKFLOWS['beta-release'], 'deploy-testing'],
    [WORKFLOWS['stable-release'], 'deploy-production'],
  ]) {
    const { source, workflow } = workflowEntry;
    assert.equal(workflow.jobs[appServiceJob].if, "needs.release.outputs.new-release-published == 'true'");
    assert.equal(workflow.jobs.validate.outputs['validated-sha'], '${{ steps.candidate.outputs.sha }}');
    assert.doesNotMatch(source, /cloudflare|CONTAINER_DEPLOYMENT_TARGET|terraform/i);
  }
  assert.equal(
    beta.jobs['deploy-testing'].steps.find((step) => step.name === '🚀 Deploy to Azure Web App (Testing)').uses,
    'azure/webapps-deploy@02a81bead70021f5284939794bcec79c271ab383',
  );
  assert.equal(
    stable.jobs['deploy-production'].steps.find((step) => step.name === '🚀 Deploy to Azure Web App (Production)').uses,
    'azure/webapps-deploy@02a81bead70021f5284939794bcec79c271ab383',
  );
  assert.doesNotMatch(
    `${WORKFLOWS['beta-release'].source}\n${WORKFLOWS['stable-release'].source}`,
    /az containerapp|wrangler deploy/,
  );

  const readmeSync = pr.jobs['sync-readme-versions'];
  assert.match(readmeSync.if, /head\.repo\s*!=\s*null/);
  assert.deepEqual(readmeSync.permissions, { contents: 'read' });
  assert.equal(readmeSync.steps[0].with.repository, '${{ github.event.pull_request.head.repo.full_name }}');
  assert.equal(readmeSync.steps[0].with.ref, '${{ github.event.pull_request.head.ref }}');
  assert.equal(readmeSync.steps[0].with['persist-credentials'], false);
});

test('Cloudflare hosting and Terraform configuration are removed', () => {
  for (const path of [
    '.github/workflows/azure-container-release.yml',
    '.github/workflows/infra-deploy.yml',
    '.github/workflows/cloudflare-container-release.yml',
    '.github/workflows/container-build.yml',
    'infra/terraform/README.md',
    'infra/terraform/bootstrap/main.tf',
    'infra/terraform/environments/testing/main.tf',
    'infra/terraform/environments/production/main.tf',
    'infra/terraform/modules/aca-platform/main.tf',
    'infra/terraform/cloudflare/bootstrap/main.tf',
    'infra/terraform/cloudflare/environments/testing/main.tf',
    'infra/terraform/cloudflare/environments/production/main.tf',
    'infra/terraform/modules/cloudflare-platform/main.tf',
    'infra/cloudflare/worker/wrangler.jsonc',
    'RefTestManagement.Hosting.Cloudflare/RefTestManagement.Hosting.Cloudflare.csproj',
  ]) {
    assert.equal(existsSync(join(ROOT, path)), false, `${path} must not be present`);
  }
});
test('PR does not publish SDK container archives or require cloud credentials', () => {
  const { source, workflow } = WORKFLOWS.pr;
  const publishJob = workflow.jobs.validate;
  const publish = publishJob.steps.find((step) => step.name === '📦 Validate SDK container publishing');

  assert.equal(publish, undefined);
  assert.deepEqual(workflow.permissions, { contents: 'read' });
  assert.doesNotMatch(source, /PublishContainer|ContainerArchiveOutputPath/);
  assert.doesNotMatch(publishJob.steps.map((step) => step.uses ?? '').join('\n'), /azure\/login/i);
  assert.doesNotMatch(source, /id-token:\s*write/);
  assert.equal(workflow.jobs['validate-infrastructure'], undefined);
  assert.doesNotMatch(source, /infra\/terraform|terraform .*apply/i);
});

test('all .NET SDK setup steps use the repository global.json', () => {
  for (const [workflowName, { workflow }] of Object.entries(WORKFLOWS)) {
    const setupSteps = Object.values(workflow.jobs ?? {}).flatMap((job) =>
      (job.steps ?? []).filter((step) => step.uses?.startsWith('actions/setup-dotnet@')),
    );
    assert.ok(setupSteps.length > 0, `${workflowName} must set up the .NET SDK`);
    for (const step of setupSteps) {
      assert.equal(
        step.with?.['global-json-file'],
        'global.json',
        `${workflowName} must install the SDK declared by global.json`,
      );
      assert.equal(
        step.with?.['dotnet-version'],
        undefined,
        `${workflowName} must not pin a separate SDK version`,
      );
    }
  }
});

test('all workflow actions stay pinned to full commit SHAs with version comments', () => {
  for (const { source } of Object.values(WORKFLOWS)) {
    const actionLines = source
      .split('\n')
      .filter((line) => /^\s+uses:/.test(line) && !line.includes('./.github/workflows/'));
    assert.ok(actionLines.length > 0);
    for (const line of actionLines.map((line) => line.trimEnd())) {
      assert.match(line, /@[0-9a-f]{40}\s+#\s+v[\w.-]+$/);
    }
  }
});

test('badge preparation pushes a badge-only child before tagging the validated candidate', (context) => {
  const fixture = createRepository();
  context.after(() => rmSync(fixture.directory, { recursive: true, force: true }));
  const outputPath = join(fixture.directory, 'github-output.txt');
  writeFileSync(outputPath, '');

  const result = runBadgePrepare({ ...fixture, outputPath });
  assert.equal(result.status, 0, result.stderr || result.stdout);
  const branchSha = remoteBranchSha(fixture.remote);
  assert.equal(git(fixture.repo, ['rev-parse', 'HEAD']), fixture.validatedSha);
  assert.equal(branchSha, readFileSync(outputPath, 'utf8').match(/^release_branch_sha=(\w+)$/m)?.[1]);
  assert.equal(remoteGit(fixture.remote, ['rev-list', '--parents', '-n', '1', branchSha]).split(' ')[1], fixture.validatedSha);
  assert.deepEqual(
    remoteGit(fixture.remote, ['diff-tree', '--no-commit-id', '--name-only', '-r', branchSha]).split('\n'),
    ['badges/pre-release.png'],
  );

  git(fixture.repo, ['checkout', '--detach', '--force', branchSha]);
  const retry = runBadgePrepare({ ...fixture, outputPath });
  assert.equal(retry.status, 0, retry.stderr || retry.stdout);
  assert.equal(git(fixture.repo, ['rev-parse', 'HEAD']), fixture.validatedSha);
  assert.equal(remoteBranchSha(fixture.remote), branchSha);

  const tag = 'v3.2.1-alpha.1';
  git(fixture.repo, ['tag', tag, fixture.validatedSha]);
  git(fixture.repo, ['push', 'origin', `refs/tags/${tag}`]);
  assert.equal(remoteGit(fixture.remote, ['rev-parse', `refs/tags/${tag}^{commit}`]), fixture.validatedSha);
});

test('a rejected badge push aborts prepare and leaves the candidate untagged', (context) => {
  const fixture = createRepository();
  context.after(() => rmSync(fixture.directory, { recursive: true, force: true }));
  const hook = join(fixture.remote, 'hooks/pre-receive');
  writeFileSync(hook, '#!/bin/sh\nwhile read old new ref; do\n  if [ "$ref" = "refs/heads/main" ]; then exit 1; fi\ndone\nexit 0\n');
  chmodSync(hook, 0o755);
  const outputPath = join(fixture.directory, 'github-output.txt');
  writeFileSync(outputPath, '');

  const result = runBadgePrepare({ ...fixture, outputPath });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /Badge branch push failed/);
  assert.equal(remoteBranchSha(fixture.remote), fixture.validatedSha);
  assert.equal(git(fixture.repo, ['tag', '--list']), '');
  assert.equal(remoteGit(fixture.remote, ['tag', '--list']), '');
  assert.equal(readFileSync(outputPath, 'utf8'), '');
});

test('badge generation failure prevents branch update and leaves the candidate untagged', (context) => {
  const fixture = createRepository();
  context.after(() => rmSync(fixture.directory, { recursive: true, force: true }));
  renameSync(join(fixture.repo, 'badges'), join(fixture.repo, 'badges-original'));
  writeFileSync(join(fixture.repo, 'badges'), 'not a directory');
  const outputPath = join(fixture.directory, 'github-output.txt');
  writeFileSync(outputPath, '');

  const result = runBadgePrepare({ ...fixture, outputPath });
  assert.notEqual(result.status, 0);
  assert.equal(remoteBranchSha(fixture.remote), fixture.validatedSha);
  assert.equal(git(fixture.repo, ['tag', '--list']), '');
  assert.equal(remoteGit(fixture.remote, ['tag', '--list']), '');
  assert.equal(readFileSync(outputPath, 'utf8'), '');
});

test('semantic-release runs badge publication before GitHub release publishing', () => {
  const execPluginIndex = releaseConfig.plugins.findIndex(
    (plugin) => Array.isArray(plugin) && plugin[0] === '@semantic-release/exec',
  );
  const githubPluginIndex = releaseConfig.plugins.indexOf('@semantic-release/github');
  assert.notEqual(execPluginIndex, -1);
  assert.ok(execPluginIndex < githubPluginIndex);
  assert.equal(
    releaseConfig.plugins[execPluginIndex][1].prepareCmd,
    'node scripts/generate-badges.mjs ${nextRelease.version} --publish',
  );

  const badgeScript = readFileSync(SCRIPT, 'utf8');
  assert.match(badgeScript, /if \(option === '--publish'\) \{\s+publishBadgeCommit\(\{/);
  assert.match(badgeScript, /checkout', '--detach', '--force'/);
  assert.match(badgeScript, /BADGE_BRANCH is required for --publish\./);
  for (const name of ['beta-release', 'stable-release']) {
    const workflow = WORKFLOWS[name].workflow;
    const releaseStep = workflow.jobs.release.steps.find((step) => step.id === 'semantic-release');
    assert.match(releaseStep.run, /set -euo pipefail/);
    assert.equal(releaseStep.env.BADGE_BRANCH, name === 'beta-release' ? 'main' : 'release');
    assert.doesNotMatch(releaseStep.run, /git (?:add|commit) badges/);
  }
});

test('CODEOWNERS and README match the active conditional semantic-release config', () => {
  const codeOwners = readFileSync(join(ROOT, '.github/CODEOWNERS'), 'utf8');
  const readme = readFileSync(join(ROOT, 'README.md'), 'utf8');
  const releaseConfig = readFileSync(join(ROOT, '.releaserc.mjs'), 'utf8');

  assert.match(codeOwners, /^\* @KristofGilis$/m);
  assert.match(codeOwners, /^\/\.releaserc\.mjs @KristofGilis$/m);
  assert.doesNotMatch(codeOwners, /^-\s+@KristofGilis$/m);
  assert.doesNotMatch(codeOwners, /^\/\.releaserc\.json\b/m);
  assert.match(
    readme,
    /Every push to `main` triggers the beta workflow, but semantic-release publishes a pre-release only when commit analysis finds a releasable change\./,
  );
  assert.match(releaseConfig, /'@semantic-release\/commit-analyzer'/);
  assert.match(releaseConfig, /releaseRules:/);
});

test('beta verifies the deployed candidate from a read-only job', () => {
  const jobs = WORKFLOWS['beta-release'].workflow.jobs;
  const gate = jobs['verify-beta'];
  assert.ok(gate.needs.includes('deploy-testing'));
  assert.deepEqual(gate.permissions, { contents: 'read' });
  assert.equal(gate.steps[0].with.ref, '${{ needs.validate.outputs.validated-sha }}');
  assert.equal(gate.steps.at(-2).run, 'node scripts/verify-beta.mjs');
  assert.match(gate.steps.at(-1).if, /deploy-testing.outputs.continuity != 'passed'/);
  assert.match(gate.steps.at(-1).run, /exit 1/);
  assert.equal(gate.steps.at(-2).env.INDEX_SHA256, '${{ needs.build.outputs.index-sha256 }}');
  assert.ok(jobs.build.outputs['index-sha256']);
  const deploy = jobs['deploy-testing'];
  const monitor = deploy.steps.findIndex(step => step.run?.includes('beta-continuity.mjs'));
  const upload = deploy.steps.findIndex(step => step.id === 'deploy');
  assert.ok(monitor > 0 && monitor < upload && upload < deploy.steps.findIndex(step => step.id === 'continuity'));
  assert.ok(deploy.outputs.continuity);
  assert.equal(deploy.steps[monitor].env.INDEX_SHA256, gate.steps.at(-2).env.INDEX_SHA256);
  assert.ok(jobs.build.steps.some(step => step.run?.includes('--stats-json')));
  assert.match(jobs.build.steps.find(step => step.id === 'publish').run, /node scripts\/startup-assets.mjs/);
  assert.equal(jobs.build.outputs['startup-assets'], '${{ steps.publish.outputs.startup-assets }}');
  assert.equal(gate.steps.at(-2).env.STARTUP_ASSETS, '${{ needs.build.outputs.startup-assets }}');
  assert.equal(deploy.steps[monitor].env.STARTUP_ASSETS, gate.steps.at(-2).env.STARTUP_ASSETS);
  const collect = deploy.steps.find(step => step.id === 'continuity');
  assert.match(collect.run, /date \+%s%3N/);
  assert.match(collect.run, /grep -qx passed/);
  assert.match(collect.run, /status=failed/);
  const check = deploy.steps.findIndex(step => step.run === 'node scripts/verify-beta.mjs --preflight');
  const login = deploy.steps.findIndex(step => step.uses?.startsWith('azure/login@'));
  assert.ok(check > 0 && check < login && login < deploy.steps.findIndex(step => step.id === 'deploy'));
  assert.equal(deploy.steps[0].with.ref, gate.steps[0].with.ref);
  assert.equal(gate.environment, deploy.environment.name);
  assert.equal(gate.steps.at(-2).env.VALIDATED_SHA, gate.steps[0].with.ref);
  assert.doesNotMatch(WORKFLOWS['beta-release'].source,
    /BETA_CONTROLLER_NAME|BETA_CONTROLLER_ADDRESS|BETA_CONTACT_EMAIL/);
});

const shell = '<app-root></app-root><script src="main-fixture.js" type="module"></script>';
const localeFiles = Object.fromEntries(['en', 'nl', 'fr', 'de'].map(code => [code, 'chunk-' + code + '.js']));
const candidate = {
  locales: localeFiles,
  revision: 'a'.repeat(40), indexHash: digest(shell), main: 'main-fixture.js', home: 'chunk-home.js',
  files: ['main-fixture.js', 'chunk-home.js', 'chunk-shared.js', ...Object.values(localeFiles)].map(name => ({ name, hash: digest('bootstrap()') })),
};
const previous = { revision: 'b'.repeat(40), indexHash: 'old-index' };
function asset(path) {
  if (path === '/index.html') return new Response(shell, { headers: { 'content-type': 'text/html' } });
  if (candidate.files.some(file => '/' + file.name === path)) return new Response('bootstrap()', { headers: { 'content-type': 'text/javascript' } });
  if (/^\/i18n\/(en|nl|fr|de)\.json$/.test(path)) {
    return new Response(readFileSync(join(ROOT, 'RefTestManagement.Ui/public', path)),
      { headers: { 'content-type': 'application/json' } });
  }
}

test('beta rejects stale builds, missing dependencies and null HTTP 200 configuration', async () => {
  const data = {
    enabledLanguages: ['en', 'fr', 'nl', 'de'], identityProvider: 'Keycloak',
    resultsEmailDelayMinutes: 0, scoreConfiguration: { passingPercentage: 0 },
    privacyNotice: { noticeVersion: '1', noticeEffectiveDate: '2026-01-01', retentionYears: 3,
      controllerName: 'Fixture', controllerAddress: 'Fixture', contactEmail: 'fixture@example.invalid' },
  };
  function probe(overrides) {
    return sample(candidate, async (url, options) => {
      const path = new URL(url).pathname;
      assert.equal(options.redirect, 'error');
      if (path === '/graphql' && JSON.parse(options.body).query.startsWith('query GetEnabledLanguages')) {
        return overrides.languages ?? Response.json({ data: { enabledLanguages: data.enabledLanguages } });
      }
      if (path === '/graphql') assert.match(JSON.parse(options.body).query, /^query BetaReadiness/);
      else assert.equal(options.method, 'GET');
      const responses = {
        '/health/ready': Response.json({ revision: candidate.revision }),
        '/health/live': new Response(null),
        '/Account/IsAuthenticated': Response.json(false),
        '/graphql': Response.json({ data }),
        ...overrides,
      };
      return responses[path] ?? asset(path);
    }, data);
  }
  for (const locale of ['en', 'nl', 'fr', 'de']) {
    const path = '/i18n/' + locale + '.json';
    for (const key of requiredMessages) {
      const data = await asset(path).json();
      const parts = key.split('.');
      const last = parts.pop();
      delete parts.reduce((node, part) => node[part], data)[last];
      await assert.rejects(probe({ [path]: Response.json(data) }), /i18n/);
    }
  }
  await probe({});
  for (const path of ['/chunk-home.js', '/chunk-shared.js', ...Object.values(localeFiles).map(name => '/' + name)]) {
    for (const fault of brokenScripts()) await assert.rejects(probe({ [path]: fault }), /chunk-/);
  }
  const changes = {
    identityProvider: 'Auth0', enabledLanguages: ['en', 'fr', 'nl', 'nl'],
    resultsEmailDelayMinutes: 30, passingPercentage: 70, noticeVersion: '1.0',
    noticeEffectiveDate: '2026-02-01', retentionYears: 2, controllerName: 'Private name',
    controllerAddress: 'Private address', contactEmail: 'private@example.invalid',
  };
  for (const [field, value] of Object.entries(changes)) {
    const changed = structuredClone(data);
    const target = field in data ? changed : field === 'passingPercentage' ? changed.scoreConfiguration : changed.privacyNotice;
    target[field] = value;
    await assert.rejects(probe({ '/graphql': Response.json({ data: changed }) }), error => {
      assert.match(error.message, new RegExp(field));
      assert.doesNotMatch(error.message, /private|fixture/i);
      return true;
    });
  }
  await probe({ '/graphql': Response.json({ data: { ...data, enabledLanguages: ['nl', 'fr', 'en', 'de'] } }) });
  for (const bad of [
    { '/health/ready': new Response(null, { status: 503 }) },
    { '/health/ready': new Response(JSON.stringify({ revision: candidate.revision })) },
    { '/health/live': new Response('<html>') },
    { languages: Response.json({ data: { enabledLanguages: null } }) },
    { languages: Response.json({ data: { enabledLanguages: [] } }) },
    { languages: Response.json({ data: { enabledLanguages: data.enabledLanguages }, errors: [{}] }) },
    { '/graphql': new Response(JSON.stringify({ data }), { headers: { 'content-type': 'text/html' } }) },
    { '/health/ready': Response.json({ revision: 'old' }) },
    { '/index.html': new Response('old') },
    { '/Account/IsAuthenticated': Response.json(true) },
    { '/graphql': new Response(null, { status: 502 }) },
    { '/graphql': new Response('<html>') },
    { '/graphql': new Response(null, { status: 302 }) },
    { '/graphql': Response.json({ data: null }) },
    { '/Account/IsAuthenticated': new Response(null, { status: 401 }) },
    { '/graphql': Response.json({ data, errors: [{ message: 'private' }] }) },
    ...Object.keys(data).map(key => ({ '/graphql': Response.json({ data: { ...data, [key]: null } }) })),
  ]) await assert.rejects(probe(bad), /^Error: Unhealthy beta sample at .*trace [a-f0-9]{32}\)$/);
  await assert.rejects(sample(candidate, () => { throw new Error('timeout'); }, data), /health\/ready/);
});

test('beta resets the warmup count, bounds retries and fails on observation errors', async () => {
  let time = 0;
  let calls = 0;
  const wait = async ms => { time += ms; };
  const clock = () => time;
  await verify(async () => { if (++calls === 3) throw new Error('cold'); }, wait, clock);
  assert.equal(calls, 16);
  assert.equal(time, 675000);
  const delays = [];
  calls = 0;
  await verify(async () => { calls++; }, async ms => { delays.push(ms); time += ms; }, clock);
  assert.deepEqual(delays, [15000, 15000, ...Array(10).fill(60000)]);
  assert.equal(calls, 13);
  await assert.rejects(verify(async () => { time += 300001; }, wait, clock), /timed out/);
  for (let failure = 4; failure <= 13; failure++) {
    calls = 0;
    await assert.rejects(verify(async () => { if (++calls === failure) throw new Error('lost'); }, wait, clock), /lost/);
    assert.equal(calls, failure);
  }
});

const controller = {
  ControllerName: 'Fixture', ControllerAddress: 'Fixture Street 1', ContactEmail: 'contact@example.invalid',
};

test('beta loads only controller fields from the API settings and retains the reviewed policy', () => {
  const expected = expectations(JSON.stringify({
    PrivacyConfiguration: { ...controller, NoticeVersion: 'other', RetentionYears: 1 },
    Identity: { Provider: 'Auth0' },
  }));
  assert.equal(expected.privacyNotice.controllerName, controller.ControllerName);
  assert.equal(expected.privacyNotice.controllerAddress, controller.ControllerAddress);
  assert.equal(expected.privacyNotice.contactEmail, controller.ContactEmail);
  assert.equal(expected.identityProvider, 'Keycloak');
  assert.equal(expected.resultsEmailDelayMinutes, 30);
  assert.equal(expected.scoreConfiguration.passingPercentage, 70);
  assert.equal(expected.privacyNotice.noticeVersion, '1.0');
  assert.equal(expected.privacyNotice.noticeEffectiveDate, '2026-08-03');
  assert.equal(expected.privacyNotice.retentionYears, 3);
});

test('beta preflight reads the validated checkout without environment secrets from any working directory', () => {
  const script = join(ROOT, 'scripts/verify-beta.mjs');
  for (const env of [{}, {
    BETA_CONTROLLER_NAME: ' ', BETA_CONTROLLER_ADDRESS: ' ', BETA_CONTACT_EMAIL: 'invalid',
  }]) {
    const result = spawnSync(process.execPath, [script, '--preflight'], { cwd: tmpdir(), env, encoding: 'utf8' });
    assert.equal(result.status, 0);
    assert.equal(result.stdout + result.stderr, '');
  }
});

test('beta rejects invalid controller settings without disclosing configuration values', () => {
  assert.throws(() => expectations('{"private":'), { message: 'Invalid beta API settings file' });
  for (const invalid of ['null', '{}', '{"PrivacyConfiguration":null}']) {
    assert.throws(() => expectations(invalid), { message: 'Missing or invalid beta expectation for controllerName' });
  }
  for (const key of Object.keys(controller)) {
    for (const value of [undefined, null, 123, '', ' ', ' padded ']) {
      const settings = { PrivacyConfiguration: { ...controller, [key]: value } };
      const field = key[0].toLowerCase() + key.slice(1);
      assert.throws(() => expectations(JSON.stringify(settings)), {
        message: 'Missing or invalid beta expectation for ' + field,
      });
    }
  }
  assert.throws(() => expectations(JSON.stringify({
    PrivacyConfiguration: { ...controller, ContactEmail: 'private' },
  })), { message: 'Missing or invalid beta expectation for contactEmail' });
});

test('beta expectations are independently reviewed, unambiguous and complete', () => {
  const settings = JSON.stringify({ PrivacyConfiguration: controller });
  const source = readFileSync(join(ROOT, 'scripts/beta-expected.json'), 'utf8');
  for (const invalid of [
    '', '{}', source.replace('2026-08-03', '2026-02-31'), source.replace('Keycloak', 'Unsupported'),
    source.replace('70', '101'), source.replace('30', '-1'), source.replace('1.0', ' '),
    source.replace('Years": 3', 'Years": 7'), source.replace('"fr"', '"de"'),
    source.replace('"fr",', ''), source.replace('"fr",', '"es", "fr",'),
    source.replace('"identityProvider"', '"identityProvider": "Auth0", "identityProvider"'),
  ]) assert.throws(() => expectations(settings, invalid));
  const approved = source.replace('70', '40').replace('30', '2');
  assert.equal(expectations(settings, approved).scoreConfiguration.passingPercentage, 40);
});

test('continuity distinguishes old service, interrupted service and cutover', async () => {
  async function exercise(samples) {
    let time = 0;
    let calls = 0;
    const passed = await monitor(candidate, () => calls > 0 ? 1 : undefined, async () => {
      const value = samples[calls++] ?? previous;
      if (value === 'bad') throw new Error('interruption');
      return value;
    }, async delay => { time += delay; }, () => time);
    return { passed, calls };
  }
  assert.deepEqual(await exercise([previous, previous, candidate, candidate, candidate]), { passed: true, calls: 5 });
  assert.deepEqual(await exercise([previous, candidate, 'bad', candidate, candidate, candidate]), { passed: false, calls: 6 });
  assert.deepEqual(await exercise(['bad']), { passed: false, calls: 1 });
  assert.equal((await exercise([previous])).passed, false);
  for (const invalid of [{ ...previous, indexHash: candidate.indexHash },
    { ...candidate, indexHash: previous.indexHash }, { ...previous, revision: 'other' }]) {
    assert.equal((await exercise([previous, invalid, candidate, candidate, candidate])).passed, false);
  }
});

test('continuity deadline is measured from upload to completion, including delayed marker observation', async () => {
  for (const finish of [299999, 300000, 300001, 302500]) {
    let time = 0;
    let remaining;
    const result = await monitor(candidate, () => time >= 2000 ? 2000 : undefined,
      async (_, budget) => {
        if (time < 270000) return previous;
        if (time === 290000) {
          remaining = budget;
          time = finish + 2000;
        }
        return candidate;
      }, async delay => { time += delay; }, () => time);
    assert.equal(remaining, 12000);
    assert.equal(result, finish <= 300000);
  }
  for (const timestamp of [undefined, -1, NaN, 9999999]) {
    let time = 0;
    assert.equal(await monitor(candidate, () => time ? timestamp : undefined,
      async () => candidate, async delay => { time += delay; }, () => time), false);
    assert.ok(time <= 30 * 60_000);
  }
});

function brokenScripts() {
  const js = body => new Response(body, { headers: { 'content-type': 'text/javascript' } });
  return [
    new Response(null, { status: 404 }), new Response(null, { status: 503 }),
    new Response(null, { status: 307 }), new Response('bootstrap()'),
    js('<html>'), js(''), js('modified()'),
  ];
}

test('public cutover probe rejects broken auth, scripts and every catalog even on the previous build', async () => {
  const request = (revision, bad, replacement) => async (url, options) => {
    assert.equal(options.cache, 'no-store');
    assert.equal(options.redirect, 'error');
    const path = new URL(url).pathname;
    if (path === bad) return replacement;
    if (path === '/health/ready') return Response.json({ revision });
    if (path === '/health/live') return new Response(null);
    if (path === '/Account/IsAuthenticated') return Response.json(false);
    if (path === '/graphql') return Response.json({ data: { enabledLanguages: ['en', 'fr', 'nl', 'de'] } });
    return asset(path);
  };
  for (const revision of [candidate.revision, previous.revision]) {
    const run = (path, response) => servingRevision(candidate, 12000, request(revision, path, response));
    for (const key of ['cancel', 'close']) {
      const data = await asset('/i18n/fr.json').json();
      delete data.common[key];
      const result = run('/i18n/fr.json', Response.json(data));
      if (revision === previous.revision) await result;
      else await assert.rejects(result, /i18n/);
    }
    assert.equal((await run()).revision, revision);
    for (const path of ['/chunk-home.js', '/chunk-shared.js', ...Object.values(localeFiles).map(name => '/' + name)]) {
      if (revision === previous.revision) await run(path, new Response(null, { status: 503 }));
      else for (const fault of brokenScripts()) await assert.rejects(run(path, fault), /chunk-/);
    }
    for (const path of ['/Account/IsAuthenticated', '/main-fixture.js', '/i18n/en.json',
      '/i18n/nl.json', '/i18n/fr.json', '/i18n/de.json']) {
      await assert.rejects(run(path, new Response('private', { status: 503 })), error =>
        error.message.includes(path) && !error.message.includes('private'));
    }
    await assert.rejects(run('/Account/IsAuthenticated', Response.json('false')));
    await assert.rejects(run('/main-fixture.js', new Response('<html>', { headers: { 'content-type': 'text/javascript' } })));
    await assert.rejects(run('/i18n/fr.json', Response.json({ home: {} })));
    await assert.rejects(run('/i18n/de.json', new Response('<html>')));
    await assert.rejects(run('/main-fixture.js', new Response(null, { status: 307 })));
    await assert.rejects(run('/index.html', new Response('<app-root></app-root><script src="//other.invalid/main-test.js"></script>',
      { headers: { 'content-type': 'text/html' } })));
  }

  // The deadline must include reading a stalled shared module, not only receiving headers.
  const keepAlive = setTimeout(() => {}, 1000);
  try {
    const healthy = request(candidate.revision);
    await assert.rejects(servingRevision(candidate, 100, async (url, options) => {
      if (!url.endsWith('/chunk-shared.js')) return healthy(url, options);
      return {
        status: 200, headers: new Headers({ 'content-type': 'application/javascript' }),
        arrayBuffer: () => new Promise((_, reject) =>
          options.signal.addEventListener('abort', () => reject(options.signal.reason))),
      };
    }), /chunk-shared/);
  } finally {
    clearTimeout(keepAlive);
  }

  let time = 0;
  let calls = 0;
  const passed = await monitor(candidate, () => time ? 1000 : undefined, async (build, budget) => {
    const interrupted = ++calls === 2;
    return servingRevision(build, budget, request(candidate.revision,
      interrupted ? '/Account/IsAuthenticated' : undefined, new Response(null, { status: 503 })));
  }, async delay => { time += delay; }, () => time);
  assert.equal(calls, 5);
  assert.equal(passed, false);
});

test('sample timeout includes response body and aborts unfinished reads', async () => {
  const keepAlive = setTimeout(() => {}, 1000);
  try {
    await assert.rejects(servingRevision(candidate, 15, async (_, { signal }) => ({
      status: 200, headers: new Headers({ 'content-type': 'application/json' }),
      json: () => new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason))),
    })), /health\/ready/);
  } finally {
    clearTimeout(keepAlive);
  }
});

const startupData = expectations(JSON.stringify({ PrivacyConfiguration: {
  ControllerName: 'Fixture', ControllerAddress: 'Fixture', ContactEmail: 'fixture@example.invalid',
} }));

function startupResponse(path) {
  if (path === '/health/ready') return Response.json({ revision: candidate.revision });
  if (path === '/health/live') return new Response(null);
  if (path === '/Account/IsAuthenticated') return Response.json(false);
  if (path === '/graphql') return Response.json({ data: startupData });
  return asset(path);
}

const probes = {
  readiness: request => sample(candidate, request, startupData),
  continuity: request => servingRevision(candidate, 12000, request),
};

for (const [name, run] of Object.entries(probes)) {
  for (const [target, limit] of [['/graphql', 5000], ['/i18n/en.json', 10000]]) {
    test(name + ' bounds startup headers and body for ' + target, async t => {
      t.mock.timers.enable({ apis: ['setTimeout'] });
      let now = 0;
      t.mock.method(performance, 'now', () => now);
      for (const body of [false, true]) {
        for (const elapsed of [limit - 1, limit, limit + 1]) {
          const entered = Promise.withResolvers();
          const release = Promise.withResolvers();
          let delayed = false;
          const result = run(async (url, { signal }) => {
            const path = new URL(url).pathname;
            const response = startupResponse(path);
            if (delayed || path !== target) return response;
            delayed = true;
            const stall = async () => {
              entered.resolve(signal);
              await release.promise; // Deliberately ignore cancellation.
            };
            if (body) {
              const json = response.json.bind(response);
              response.json = async () => { await stall(); return json(); };
            } else await stall();
            return response;
          });
          const signal = await entered.promise;
          now += elapsed;
          t.mock.timers.tick(elapsed);
          const expired = elapsed >= limit;
          if (expired) await assert.rejects(result, error => error.message.includes(target));
          assert.equal(signal.aborted, expired);
          release.resolve();
          if (!expired) await result;
        }
      }
    });
  }
}

test('catalog reads share the remaining sample budget and retire together', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let now = 0;
  t.mock.method(performance, 'now', () => now);
  const started = Promise.withResolvers();
  const signals = [];
  const result = servingRevision(candidate, 12000, async (url, { signal }) => {
    const path = new URL(url).pathname;
    if (path === '/index.html') {
      now = 11000;
      t.mock.timers.tick(now);
    }
    if (path.startsWith('/i18n/')) {
      signals.push(signal);
      if (signals.length === 4) started.resolve();
      return new Promise(() => {});
    }
    return startupResponse(path);
  });
  await started.promise;
  now = 12000;
  t.mock.timers.tick(1000);
  await assert.rejects(result, /i18n/);
  assert.ok(signals.every(signal => signal.aborted));
});

for (const [name, run] of Object.entries(probes)) {
  for (const locale of Object.keys(localeFiles)) {
    test(name + ' checks the browser catalog request for ' + locale, async () => {
      const target = '/i18n/' + locale + '.json';
      for (const fault of ['missing', 'incomplete', 'redirect', 'mime', 'healthy']) {
        const requests = [];
        const start = Date.now();
        const result = run(async url => {
          const { pathname, search } = new URL(url);
          if (pathname !== target) return startupResponse(pathname);
          requests.push(search);
          if (!search) return fault === 'healthy' ? new Response(null, { status: 404 }) : asset(target);
          if (fault === 'missing') return new Response(null, { status: 404 });
          if (fault === 'incomplete') return Response.json({ home: {} });
          if (fault === 'redirect') return new Response(null, { status: 302 });
          if (fault === 'mime') return new Response(await asset(target).text());
          return asset(target);
        });
        if (fault === 'healthy') await result;
        else await assert.rejects(result, error => error.message.includes(target) && !error.message.includes('?'));
        assert.equal(requests.length, 1);
        assert.match(requests[0], /^\?enforceLoading=\d{13}$/);
        const timestamp = Number(new URLSearchParams(requests[0]).get('enforceLoading'));
        assert.ok(timestamp >= start && timestamp <= Date.now());
      }
    });
  }
}

test('cutover retains the previous bare catalog check only until the candidate appears', async () => {
  let revision = previous.revision;
  const request = async url => {
    const { pathname, search } = new URL(url);
    if (pathname === '/health/ready') return Response.json({ revision });
    if (pathname.startsWith('/i18n/') && search) return new Response(null, { status: 404 });
    return startupResponse(pathname);
  };
  assert.equal((await servingRevision(candidate, 12000, request)).revision, previous.revision);
  revision = candidate.revision;
  await assert.rejects(servingRevision(candidate, 12000, request), /i18n/);
});

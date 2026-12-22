import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { monitor } from './beta-continuity.mjs';
import { expectations, sample, verify } from './verify-beta.mjs';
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
  const check = deploy.steps.findIndex(step => step.run === 'node scripts/verify-beta.mjs --preflight');
  const login = deploy.steps.findIndex(step => step.uses?.startsWith('azure/login@'));
  assert.ok(check > 0 && check < login && login < deploy.steps.findIndex(step => step.id === 'deploy'));
  assert.equal(deploy.steps[0].with.ref, gate.steps[0].with.ref);
  assert.equal(gate.environment, deploy.environment.name);
  assert.equal(gate.steps.at(-2).env.VALIDATED_SHA, gate.steps[0].with.ref);
  assert.doesNotMatch(WORKFLOWS['beta-release'].source,
    /BETA_CONTROLLER_NAME|BETA_CONTROLLER_ADDRESS|BETA_CONTACT_EMAIL/);
});

test('beta rejects stale builds, missing dependencies and null HTTP 200 configuration', async () => {
  const data = {
    enabledLanguages: ['en', 'fr', 'nl', 'de'], identityProvider: 'Keycloak',
    resultsEmailDelayMinutes: 0, scoreConfiguration: { passingPercentage: 0 },
    privacyNotice: { noticeVersion: '1', noticeEffectiveDate: '2026-01-01', retentionYears: 3,
      controllerName: 'Fixture', controllerAddress: 'Fixture', contactEmail: 'fixture@example.invalid' },
  };
  const expected = createHash('sha256').update('index').digest('hex');
  function probe(overrides) {
    return sample('sha', expected, async (url, options) => {
      const path = new URL(url).pathname;
      assert.equal(options.redirect, 'error');
      if (path === '/graphql' && JSON.parse(options.body).query.startsWith('query GetEnabledLanguages')) {
        return overrides.languages ?? Response.json({ data: { enabledLanguages: data.enabledLanguages } });
      }
      if (path === '/graphql') assert.match(JSON.parse(options.body).query, /^query BetaReadiness/);
      else assert.equal(options.method, 'GET');
      const responses = {
        '/health/ready': Response.json({ revision: 'sha' }),
        '/health/live': new Response(null),
        '/index.html': new Response('index'),
        '/Account/IsAuthenticated': Response.json(false),
        '/graphql': Response.json({ data }),
        ...overrides,
      };
      return responses[path];
    }, data);
  }
  await probe({});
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
    { '/health/ready': new Response(JSON.stringify({ revision: 'sha' })) },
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
  await assert.rejects(sample('sha', expected, () => { throw new Error('timeout'); }, data), /health\/ready/);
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
    const passed = await monitor('new', () => calls > 0, async () => {
      const value = samples[calls++] ?? 'old';
      if (value === 'bad') throw new Error('interruption');
      return value;
    }, async delay => { time += delay; }, () => time);
    return { passed, calls };
  }
  assert.deepEqual(await exercise(['old', 'old', 'new', 'new', 'new']), { passed: true, calls: 5 });
  assert.deepEqual(await exercise(['old', 'new', 'bad', 'new', 'new', 'new']), { passed: false, calls: 6 });
  assert.equal((await exercise(['old'])).passed, false);
});

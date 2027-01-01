import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';

const workflow = readFileSync(new URL('../.github/workflows/release.yml', import.meta.url), 'utf8');
const developmentWorkflow = readFileSync(new URL('../.github/workflows/dev-build.yml', import.meta.url), 'utf8');
const windowsWorkflow = readFileSync(new URL('../.github/workflows/windows-release.yml', import.meta.url), 'utf8');
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const sourceSha = 'a'.repeat(40);
const oldSha = 'b'.repeat(40);

function scriptFor(stepName, source = workflow, key = 'script', indentation = 12) {
  const lines = source.split('\n');
  const step = lines.findIndex(line => line.trim() === `- name: ${stepName}`);
  assert.notEqual(step, -1, stepName);
  const end = lines.findIndex((line, index) => index > step && /^      - /.test(line));
  const stepLines = lines.slice(step + 1, end < 0 ? undefined : end);
  const start = stepLines.findIndex(line => line.trim() === `${key}: |`);
  assert.notEqual(start, -1, stepName);
  const script = [];
  for (const line of stepLines.slice(start + 1)) {
    if (line.trim() && !line.startsWith(' '.repeat(indentation))) break;
    script.push(line.slice(indentation));
  }
  return script.join('\n');
}

const gateScript = scriptFor('Check branch, version and rollback release');
const reserveScript = scriptFor('Recheck protection and reserve a new tag');
const { default: gate } = await import('./release-gate.cjs');

const owner = {type: 'User', id: 101};
const ownerReview = {type: 'required_reviewers', prevent_self_review: false,
  reviewers: [{type: 'User', reviewer: owner}]};

function harness({ deployment = 'production', version = '1.1.9', mode = 'publish',
  ref = 'refs/heads/master', head = sourceSha, existing, race, rules, releases = [], latest = 'v1.1.8',
  repositoryOwner = owner, bypass = false, failure = 404, iosBuild = '' } = {}) {
  const tags = new Map();
  if (existing) tags.set(`tags/v${version}`, existing);
  const outputs = {};
  const writes = [];
  const context = { eventName: 'workflow_dispatch', ref, sha: sourceSha, repo: {owner: 'fixture', repo: 'app'},
    payload: { repository: {owner: repositoryOwner}, inputs: { deployment, mode, version, ios_build: iosBuild } } };
  const github = { paginate: async () => releases, rest: {
    git: {
      async getRef({ref}) {
        if (ref.startsWith('heads/')) return {data: {object: {sha: head}}};
        if (!tags.has(ref)) throw Object.assign(new Error('unavailable'), {status: failure});
        return {data: {object: {sha: tags.get(ref)}}};
      },
      async createRef({ref, sha}) {
        if (race) throw Object.assign(new Error('concurrent tag'), {status: 422});
        writes.push({ref, sha});
        tags.set(ref.slice(5), sha);
      },
    },
    repos: {
      listReleases() {},
      getLatestRelease: async () => ({data: {tag_name: latest}}),
      getEnvironment: async () => ({data: {can_admins_bypass: bypass, protection_rules: rules ?? [ownerReview]}}),
    },
  }};
  const core = {warning(message) {outputs.warning = message;}, summary: {
    addHeading() {return this;}, addCodeBlock(command) {outputs.command = command; return this;},
    addRaw() {return this;}, async write() {},
  }, setOutput(key, value) {outputs[key] = value;}};
  const run = async script => {
    const load = path => {assert.equal(path, './scripts/release-gate.cjs'); return gate;};
    await new AsyncFunction('github', 'context', 'core', 'require', script)(github, context, core, load);
  };
  return { outputs, writes, prepare: () => run(gateScript), reserve: () => run(reserveScript) };
}

for (const [deployment, ref, version] of [['production', 'refs/heads/master', '1.1.9'], ['stable-beta', 'refs/heads/master', '1.1.9'], ['beta', 'refs/heads/dev', '1.1.9-dev.1']]) {
  test(`${deployment} preflight is read-only and publication reserves the built SHA once`, async t => {
    const h = harness({deployment, ref, version});
    await h.prepare();
    assert.deepEqual(h.outputs, {rollback: '1.1.8'});
    assert.deepEqual(h.writes, []);
    const env = {RELEASE_TAG: `v${version}`, RELEASE_SOURCE_SHA: sourceSha, REVIEWED_ROLLBACK: '1.1.8'};
    for (const [key, value] of Object.entries(env)) {
      const previous = process.env[key];
      t.after(() => {if (previous == null) delete process.env[key]; else process.env[key] = previous;});
      process.env[key] = value;
    }
    await h.reserve();
    await assert.rejects(h.reserve(), /exists/);
    assert.deepEqual(h.writes, [{ref: `refs/tags/v${version}`, sha: sourceSha}]);
    await assert.rejects(harness({deployment, ref, version, race: true}).reserve(), /concurrent/);
    if (deployment !== 'beta') await assert.rejects(harness({deployment, latest:'v1.1.7'}).reserve(), /Rollback/);
  });
}

test('stable-beta is owner-approved on master, with an independent Beta account channel', async () => {
  for (const opts of [{ref: 'refs/heads/dev'}, {rules: []}, {bypass: true}, {iosBuild: '71'}, {version: '1.1.9-dev.2'}]) {
    const h = harness({deployment: 'stable-beta', ...opts});
    await assert.rejects(h.prepare());
    await assert.rejects(h.reserve());
    assert.deepEqual(h.writes, []);
  }
  assert(workflow.includes('account_channel: ${{ needs.prepare.outputs.channel }}'));
  assert.equal((workflow.match(/artifacts\/(?:macos|linux) [^\n]*"\$EXPECTED_CHANNEL"/g) || []).length, 3);
  assert(workflow.includes('plan --environment "$DEPLOYMENT"'));
  assert(workflow.includes('verify-ci --environment "$DEPLOYMENT"'));
  assert.equal((workflow.match(/inputs.deployment == 'production' && 'APPLE_ICLOUD_PROVISIONING_PROFILE_BASE64' \|\| 'APPLE_BETA_ICLOUD_PROVISIONING_PROFILE_BASE64'/g) || []).length, 2);
});

test('optional iOS handoff binds the immutable source and stays unsigned by default', async () => {
  const h = harness({mode: 'dry-run', iosBuild: '42'});
  await h.prepare();
  assert.equal(h.outputs.command, `python3 -I scripts/package-ios.py --deployment production --version 1.1.9 --build 42 --source ${sourceSha} --rollback 1.1.8`);
  assert.deepEqual(h.writes, []);
  await assert.rejects(harness({iosBuild: '1 --out other'}).prepare(), /Invalid iOS/);
});

test('production requires exactly the repository owner before building and after approval', async () => {
  const other = {type: 'User', reviewer: {id: 202}};
  for (const args of [
    {repositoryOwner: null}, {repositoryOwner: {type: 'Organization', id: 101}}, {bypass: null},
    {rules: [ownerReview, ownerReview]}, {rules: [{...ownerReview, prevent_self_review: true}]},
    {rules: [{...ownerReview, reviewers: [other]}]},
    {rules: [{...ownerReview, reviewers: [...ownerReview.reviewers, other]}]},
    {rules: [{...ownerReview, reviewers: [{type: 'Team', reviewer: {id: 101}}]}]},
    {rules: [{...ownerReview, reviewers: []}]},
  ]) {
    const h = harness(args);
    await assert.rejects(h.prepare(), /owner-only approval/);
    await assert.rejects(h.reserve(), /owner-only approval/);
    assert.deepEqual(h.writes, []);
  }
});

test('stale refs, existing tags, drafts, missing protection and indeterminate APIs stop release', async () => {
  for (const args of [{ref:'refs/heads/dev'}, {ref:'refs/tags/v1.1.9'}, {head:oldSha}, {existing:sourceSha},
    {existing:oldSha}, {failure:403}, {failure:500}, {rules:[]}, {bypass:true}, {latest:'v1.1.10'},
    {rules:[{type:'required_reviewers', prevent_self_review:false, reviewers:[{}]}]},
    {rules:[{type:'required_reviewers', prevent_self_review:true, reviewers:[]}]},
    {releases:[{tag_name:'v1.1.9',draft:true}]}, {releases:[{tag_name:'v1.2.0'}]}, {version:'1.1.9-dev.1'}]) {
    const h = harness(args);
    await assert.rejects(h.prepare());
    assert.deepEqual(h.writes, []);
  }
  for (const mode of ['dry-run','package']) {
    const h = harness({mode, rules:[]});
    await h.prepare();
    assert.match(h.outputs.warning, /owner-only approval/);
    await assert.rejects(h.reserve());
    assert.deepEqual(h.writes, []);
  }
});

for (const [name, source] of [['Release', workflow], ['Development Build', developmentWorkflow]]) {
  test(`${name} keeps the native ARM asset runtime on macOS 26 and Intel on macOS 15`, () => {
    const macosJob = source.match(/\n  macos:\n[\s\S]*?(?=\n  [\w-]+:|$)/)?.[0];
    assert(macosJob, `${name} must retain its macOS build job`);
    assert.match(macosJob, /runs-on: \$\{\{ matrix\.runner \}\}/);
    assert.match(macosJob, /- arch: arm64\n\s+rid: osx-arm64\n\s+runner: macos-26\n/);
    assert.match(macosJob, /- arch: x64\n\s+rid: osx-x64\n\s+runner: macos-15-intel\n/);
    assert.match(macosJob, /DEVELOPER_DIR: \/Applications\/Xcode_26\.3\.app\/Contents\/Developer\n/);
    assert.match(macosJob, /xcrun assetutil -Z/);
    assert.match(macosJob, /iconutil --convert iconset/);
    assert.match(macosJob, /codesign --verify --deep --strict/);
  });

  test(`${name} confines Apple credentials to setup and cleans before artifact upload`, () => {
    const macosJob = source.match(/\n  macos:\n[\s\S]*?(?=\n  [\w-]+:|$)/)?.[0];
    assert.match(source, /\npermissions:\n  contents: read\n/);
    assert.match(macosJob, /timeout-minutes: 360/);
    assert.match(macosJob, /run: python3 -I (?:\.ci-macos-signing\/)?scripts\/macos\/ci-signing\.py\n/);
    assert.match(macosJob, /Remove Apple signing credentials\n\s+if: always\(\)/);
    assert(macosJob.indexOf('ci-signing.py cleanup') < macosJob.indexOf('actions/upload-artifact@'));
    assert.match(macosJob, /path: \$\{\{ runner\.temp \}\}\/libzora-notary-results\/\*\.json/);
    assert.doesNotMatch(macosJob, /echo.*APPLE_|path:.*libzora-apple-signing/);
  });
}

test('only the unified release publisher can write, after review and inventory checks', () => {
  assert.match(workflow, /default: dry-run/);
  assert.match(workflow, /default: beta/);
  assert.equal((workflow.match(/contents: write/g) || []).length, 1);
  assert.equal((workflow.match(/if: needs.prepare.outputs.build == 'true'/g) || []).length, 3);
  assert.match(workflow, /needs: \[prepare, windows, linux, macos\]/);
  assert.match(workflow, /ref: \$\{\{ github\.workflow_sha \}\}\n\s+path: \.ci-macos-signing/);
  assert.match(workflow, /APPLE_BETA_ICLOUD_PROVISIONING_PROFILE_BASE64/);
  assert.match(workflow, /if: steps.version.outputs.build == 'true'/);
  const publish = workflow.slice(workflow.indexOf('\n  github-release:'));
  assert.match(publish, /needs: \[prepare, review\]/);
  assert.match(publish, /inputs.mode == 'publish'/);
  assert.match(publish, /inputs.deployment == 'beta' && 'client-beta' \|\| 'client-production'/);
  const steps = ['Recheck reviewed inventory', 'scripts/calibre-components.py --check-release', 'Create update manifest', 'verify-ci', 'reserve a new tag', 'gh release create'];
  let last = -1;
  for (const step of steps) {assert(publish.indexOf(step) > last, step); last = publish.indexOf(step);}
  assert.doesNotMatch(workflow, /--clobber|gh release (edit|upload)|--generate-notes/);
  for (const preview of [developmentWorkflow, windowsWorkflow]) {
    assert.doesNotMatch(preview, /contents: write|gh release|git push|createRef/);
    assert.match(preview, /actions\/upload-artifact@/);
  }
  assert.match(windowsWorkflow, /workflow_call:/);
  assert.doesNotMatch(windowsWorkflow, /workflow_dispatch/);
  assert.match(windowsWorkflow, /ref: \$\{\{ github.sha \}\}/);
  for (const source of [workflow, developmentWorkflow]) assert.match(source, /uses: \.\/\.github\/workflows\/windows-release.yml/);
  assert.doesNotMatch(developmentWorkflow, /CHANGELOG|generate-development-notes|--notes-file/i);
  assert.match(developmentWorkflow, /if: github\.ref == 'refs\/heads\/dev' \|\| github\.ref == 'refs\/heads\/master'/);
  assert.match(developmentWorkflow, /cancel-in-progress: false/);
});

test('optional R2 sync is only after reviewed publication, never in preview or packaging', () => {
  const start = workflow.indexOf('- name: Mirror published desktop packages');
  assert(start > workflow.indexOf('gh release create'));
  const step = workflow.slice(start, workflow.indexOf('\n      - name:', start));
  assert.match(step, /github.repository == 'kingstacker\/Libzora' && vars.DOWNLOAD_R2_ENABLED == 'true'/);
  assert.match(step, /continue-on-error: true/);
  assert.match(step, /python3 -I scripts\/download-mirror.py publish --tag "\$RELEASE_TAG" --packages artifacts --prune/);
  assert.doesNotMatch(step, /GH_TOKEN|github\.token|APPLE_/);
  assert.match(step, /secrets\.DOWNLOAD_R2_SECRET_ACCESS_KEY/);
  for (const other of [workflow.replace(step, ''), developmentWorkflow, windowsWorkflow]) {
    assert.doesNotMatch(other, /secrets\.DOWNLOAD_R2_|download-mirror\.py publish/);
  }
});

test('development versions still advance from stable and existing development releases without changelogs', async () => {
  const script = scriptFor('Resolve version', developmentWorkflow);
  for (const [base, expected] of [['', '1.1.9-dev.4'], ['1.2.0-dev', '1.2.0-dev.1']]) {
    const outputs = {};
    const github = {
      paginate: async () => [{ tag_name: 'v1.1.9-dev.1' }, { tag_name: 'v1.1.9-dev.3' }, { tag_name: 'v1.1.8' }],
      rest: { repos: { getLatestRelease: async () => ({ data: { tag_name: 'v1.1.8', draft: false, prerelease: false } }), listReleases() {} } },
    };
    const context = { repo: { owner: 'example', repo: 'app' } };
    const core = { setOutput: (name, value) => { outputs[name] = value; }, info() {} };
    await new AsyncFunction('github', 'context', 'core', 'process', script)(github, context, core, { env: { BASE_VERSION: base } });
    assert.deepEqual(outputs, { version: expected });
  }
});

const publicationCases = [
  { label: 'explicit pre-release', source: workflow, version: '1.1.9-dev.4', publishStep: 'Create GitHub Release' },
  { label: 'stable release', source: workflow, version: '1.1.9', publishStep: 'Create GitHub Release', stable: true },
].flatMap(release => (release.stable ? ['prepared bilingual notes'] : ['missing', 'mismatched'])
  .map(changelogState => ({ ...release, changelogState })));
for (const { label, source, version, publishStep, stable, changelogState } of publicationCases) {
  const testName = stable ? 'stable release manifest retains prepared bilingual notes'
    : `${label} manifest and mocked publication with ${changelogState}`;
  test(testName, t => {
    const root = mkdtempSync(join(tmpdir(), 'libzora-development-workflow-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const artifacts = join(root, 'artifacts');
    const bin = join(root, 'bin');
    mkdirSync(artifacts);
    mkdirSync(bin);
    const components = join(root, 'obj', 'release-components');
    mkdirSync(components, { recursive: true });
    const extras = ['calibre-converter-9.21.0-win-x64.zip', 'calibre-source-9.21.0-win-x64.zip', 'CALIBRE-SHA256SUMS.txt'];
    for (const file of extras) writeFileSync(join(components, file), 'fixture');
    const names = [`Libzora-${version}-win-x64-setup.exe`, `Libzora-${version}-win-x64-portable.zip`,
      `Libzora-${version}-osx-arm64.dmg`, `Libzora-${version}-osx-x64.dmg`,
      `libzora_${version}_amd64.deb`, `libzora_${version}_arm64.deb`, `Libzora-${version}-linux-x64.tar.gz`, `Libzora-${version}-linux-arm64.tar.gz`, 'SHA256SUMS.txt'];
    for (const name of names) writeFileSync(join(artifacts, name), 'fixture');
    if (changelogState === 'mismatched') {
      writeFileSync(join(root, 'CHANGELOG.md'), '## 未发布\n- Must not be published\n## 1.1.9\n- Not a development note\n');
      writeFileSync(join(root, 'CHANGELOG.en.md'), 'No matching sections');
    }
    if (stable) {
      writeFileSync(join(root, 'libzora-release-notes.md'), 'Prepared Chinese notes\n');
      writeFileSync(join(root, 'libzora-release-notes.en.md'), 'Prepared English notes\n');
    }
    // Portable stat adapter and a local gh recorder: no real GitHub API or release is used.
    const shebang = `#!${process.execPath}\n`;
    writeFileSync(join(bin, 'stat'), shebang + `const { statSync } = require('node:fs');\nif (process.argv[2] !== '-c%s') process.exit(1);\nconsole.log(statSync(process.argv[3]).size);\n`, { mode: 0o755 });
    const recording = join(root, 'gh-arguments.json');
    writeFileSync(join(bin, 'gh'), shebang + `if (process.argv[3] === 'view') process.exit(1);\nrequire('node:fs').writeFileSync(process.env.GH_RECORDING, JSON.stringify(process.argv.slice(2)));\n`, { mode: 0o755 });
    const env = { ...process.env, PATH: `${bin}:${process.env.PATH}`, DEV_VERSION: version,
      RELEASE_TAG: `v${version}`, GITHUB_REPOSITORY: 'example/app', GITHUB_SHA: sourceSha,
      GH_TOKEN: 'fixture-only', GH_RECORDING: recording, RUNNER_TEMP: root };
    const run = step => {
      const result = spawnSync('bash', ['-c', scriptFor(step, source, 'run', 10)],
        { cwd: root, env, encoding: 'utf8' });
      assert.equal(result.status, 0, result.stderr || result.error?.message);
    };
    run('Create update manifest');
    const manifest = JSON.parse(readFileSync(join(artifacts, 'update-manifest.json'), 'utf8'));
    assert.equal(manifest.tag_name, `v${version}`);
    assert.equal(manifest.body, stable ? 'Prepared Chinese notes\n' : '');
    assert.equal(manifest.body_en, stable ? 'Prepared English notes\n' : '');
    assert.equal(manifest.prerelease, !stable);
    assert.equal(manifest.draft, false);
    assert.deepEqual(manifest.assets.map(asset => asset.name).sort(), names.sort());
    for (const asset of manifest.assets) {
      assert.equal(asset.browser_download_url, `https://github.com/example/app/releases/download/v${version}/${asset.name}`);
      assert.equal(asset.size, 7);
    }
    run(publishStep);
    const args = JSON.parse(readFileSync(recording, 'utf8'));
    assert.deepEqual(args.slice(0, 3), ['release', 'create', `v${version}`]);
    assert(args.includes('--verify-tag'));
    assert.equal(args[args.indexOf('--title') + 1], `Libzora v${version}`);
    assert.equal(args.includes('--prerelease'), !stable);
    assert.equal(args.includes('--notes-file'), !!stable);
    assert(args.includes('artifacts/update-manifest.json'));
    for (const name of names) assert(args.includes(`artifacts/${name}`));
    assert.deepEqual(args.filter(arg => arg.startsWith('artifacts/')).sort(),
      [...names, 'update-manifest.json'].map(name => `artifacts/${name}`).sort());
    assert(!args.some(arg => arg.includes('release-components') || /calibre-/i.test(arg)));
    if (stable) return;
    const description = args[args.indexOf('--notes') + 1];
    assert.match(description, /Development build/);
    assert.match(description, /Assets.*SHA256SUMS\.txt/);
    assert.doesNotMatch(description, /Must not be published|Not a development note/);
    assert(args.includes('artifacts/update-manifest.json'));
    for (const name of names) assert(args.includes(`artifacts/${name}`));
    if (changelogState === 'mismatched') {
      assert.equal(readFileSync(join(root, 'CHANGELOG.md'), 'utf8'), '## 未发布\n- Must not be published\n## 1.1.9\n- Not a development note\n');
      assert.equal(readFileSync(join(root, 'CHANGELOG.en.md'), 'utf8'), 'No matching sections');
    }
  });
}

test('only stable releases extract both prepared changelog sections', () => {
  assert.match(workflow, /Generate detailed changelog\n\s+if: inputs.deployment != 'beta'/);
  const notes = scriptFor('Generate detailed changelog', workflow, 'run', 10);
  for (const language of ['zh-CN', 'en-US']) {
    assert(notes.includes(`--notes ${language}`));
    assert(notes.includes(`<!-- libzora-release-notes:${language} -->`));
  }
  assert.doesNotMatch(notes, /git log/);
});


test('desktop releases verify the same locked component inventory twice without publishing it', () => {
  for (const source of [workflow, developmentWorkflow, windowsWorkflow]) {
    assert.doesNotMatch(source, /Calibre-\*|name: Calibre-|\/components\/\*|obj\/release-components/);
    assert.doesNotMatch(source, /COMPONENTS_RELEASE_TOKEN|publish-components\.py|bundle-calibre-converter\.py/);
    assert.doesNotMatch(source, /path: artifacts\/(development-)?linux\/\*\s*\n/);
  }
  assert.equal((workflow.match(/calibre-components\.py --check-release > "\$RUNNER_TEMP\/components\.sha256"/g) || []).length, 2);
  assert.equal((workflow.match(/components\.sha256" \| sha256sum/g) || []).length, 2);
  for (const source of [workflow, developmentWorkflow]) {
    assert.match(source, /calibre-components\.py --rid [^\n]+\n\s+--verify-manifest/);
  }
});

test('new component revisions require a separate manual owner dispatch and isolated credentials', () => {
  const source = readFileSync(new URL('../.github/workflows/calibre-components.yml', import.meta.url), 'utf8');
  assert.match(source, /workflow_dispatch:/);
  assert.doesNotMatch(source, /workflow_call:|pull_request|push:|contents: write|ICLOUD_PROVISIONING|gh release create|git push/);
  assert.match(source, /github\.actor == github\.repository_owner/);
  assert.match(source, /github\.ref == 'refs\/heads\/dev'/);
  assert.match(source, /if: always\(\) && runner\.os == 'macOS'/);
  assert.equal((source.match(/secrets\.COMPONENTS_RELEASE_TOKEN/g) || []).length, 2);
  assert.equal((source.match(/secrets\.CALIBRE_FEED_SIGNING_KEY/g) || []).length, 1);
  const signing = source.slice(source.indexOf('  sign-feed:'), source.indexOf('  promote-feed:'));
  assert.match(signing, /environment: component-signing/);
  assert.match(signing, /secrets\.CALIBRE_FEED_SIGNING_KEY/);
  assert.doesNotMatch(signing, /COMPONENTS_RELEASE_TOKEN|DOWNLOAD_R2_|APPLE_/);
  assert.doesNotMatch(workflow, /CALIBRE_FEED_SIGNING_KEY/);
  const sequence = ['publish-components.py check', 'ci-signing.py components', 'bundle-calibre-converter.py',
    'ci-signing.py cleanup', 'publish-components.py review', 'environment: client-beta',
    'secrets.COMPONENTS_RELEASE_TOKEN', 'publish-components.py publish', 'Reviewed-component-lock',
    'secrets.DOWNLOAD_R2_SECRET_ACCESS_KEY', 'publish-components.py mirror'];
  let last = -1;
  for (const step of sequence) {assert(source.indexOf(step) > last, step); last = source.indexOf(step);}
});

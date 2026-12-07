import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import test from 'node:test';

const workflow = readFileSync(new URL('../.github/workflows/release.yml', import.meta.url), 'utf8');
const developmentWorkflow = readFileSync(new URL('../.github/workflows/dev-build.yml', import.meta.url), 'utf8');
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

const prepareScript = scriptFor('Resolve release tag');
const publishScript = scriptFor('Create or verify release tag after successful builds');

function harness({ tags = {}, requested = '', event = 'push', ref = 'refs/heads/master',
                   version = '1.1.6-dev.1', releases = [], raceSha } = {}) {
  const refs = new Map(Object.entries(tags));
  const calls = [];
  const outputs = {};
  const error = status => Object.assign(new Error(`HTTP ${status}`), { status });
  const github = {
    paginate: async () => releases,
    rest: {
      repos: {
        listReleases() {},
        getContent: async () => ({ data: { content: Buffer.from(`<Project><Version>${version}</Version></Project>`).toString('base64') } }),
        compareCommitsWithBasehead: async () => ({ data: { status: 'ahead' } }),
        getCommit: async ({ ref: revision }) => {
          calls.push(['getCommit', revision]);
          if (revision.startsWith('refs/tags/')) {
            const name = revision.slice('refs/tags/'.length);
            if (!refs.has(name)) throw error(404);
            return { data: { sha: refs.get(name) } };
          }
          assert.equal(revision, sourceSha);
          return { data: { sha: sourceSha } };
        },
      },
      git: {
        getRef: async ({ ref: name }) => {
          calls.push(['getRef', name]);
          if (!refs.has(name.slice('tags/'.length))) throw error(404);
          return { data: { object: { type: 'commit', sha: refs.get(name.slice('tags/'.length)) } } };
        },
        createRef: async ({ ref: name, sha }) => {
          calls.push(['createRef', name, sha]);
          if (raceSha) {
            refs.set(name.slice('refs/tags/'.length), raceSha);
            throw error(422);
          }
          assert(!refs.has(name.slice('refs/tags/'.length)), 'Never overwrite an existing tag');
          refs.set(name.slice('refs/tags/'.length), sha);
        },
        updateRef: async () => assert.fail('Tags must never be moved'),
      },
    },
  };
  const context = { eventName: event, ref, sha: sourceSha, repo: { owner: 'example', repo: 'app' } };
  const core = { setOutput: (name, value) => { outputs[name] = value; }, info() {} };
  // Inject only the three environment values the scripts read. No real API is used.
  const env = { REQUESTED_TAG: requested, RELEASE_TAG: 'v1.1.6', RELEASE_SOURCE_SHA: sourceSha };
  const run = script => new AsyncFunction('github', 'context', 'core', 'process', script)(github, context, core, { env });
  return { refs, calls, outputs, env, prepare: () => run(prepareScript), publish: () => run(publishScript) };
}

test('automatic preparation pins SHA without creating a tag', async () => {
  const h = harness();
  await h.prepare();
  assert.deepEqual(h.outputs, { tag: 'v1.1.6', source_sha: sourceSha, publish: 'true' });
  assert.equal(h.refs.size, 0);
  assert(!h.calls.some(c => c[0] === 'createRef'));
});

test('failed build can prepare the same unconsumed version again', async () => {
  const h = harness();
  await h.prepare();
  await h.prepare();
  assert.equal(h.outputs.tag, 'v1.1.6');
  assert.equal(h.refs.size, 0);
});

test('master push skips a previously existing stable tag', async () => {
  const h = harness({ tags: { 'v1.1.6': oldSha } });
  await h.prepare();
  assert.deepEqual(h.outputs, { publish: 'false' });
  assert.equal(h.refs.get('v1.1.6'), oldSha);
});

test('manual implicit rebuild refuses an existing tag', async () => {
  const h = harness({ tags: { 'v1.1.6': oldSha }, event: 'workflow_dispatch' });
  await assert.rejects(h.prepare(), /specify it explicitly/);
  assert.equal(h.refs.get('v1.1.6'), oldSha);
});

test('explicit rebuild checks out the tagged commit, not the workflow branch', async () => {
  const h = harness({ tags: { 'v1.1.5': oldSha }, requested: 'v1.1.5', event: 'workflow_dispatch' });
  await h.prepare();
  assert.deepEqual(h.outputs, { tag: 'v1.1.5', source_sha: oldSha, publish: 'true' });
  assert(!h.calls.some(c => c[0] === 'createRef'));
});

test('explicit missing tags fail before building', async () => {
  await assert.rejects(harness({ requested: 'v1.1.5', event: 'workflow_dispatch' }).prepare(), /HTTP 404/);
});

test('tag push pins its commit even if another requested tag was supplied', async () => {
  const h = harness({ tags: { 'v1.1.5': oldSha }, requested: 'v1.1.6', ref: 'refs/tags/v1.1.5' });
  await h.prepare();
  assert.equal(h.outputs.tag, 'v1.1.5');
  assert.equal(h.outputs.source_sha, oldSha);
});

test('invalid development version or requested tag is rejected', async () => {
  await assert.rejects(harness({ version: '1.1.6' }).prepare(), /X.Y.Z-dev.N/);
  await assert.rejects(harness({ requested: 'not-a-release', event: 'workflow_dispatch' }).prepare(), /Invalid release tag/);
});

test('reachable newer development releases retain version promotion behavior', async () => {
  const h = harness({ releases: [{ tag_name: 'v1.1.7-dev.2', draft: false }] });
  await h.prepare();
  assert.equal(h.outputs.tag, 'v1.1.7');
  assert.equal(h.outputs.source_sha, sourceSha);
  assert.equal(h.refs.size, 0);
});

test('successful publication creates the tag at exactly the built SHA', async () => {
  const h = harness();
  await h.publish();
  assert.deepEqual(h.calls.filter(c => c[0] === 'createRef'), [['createRef', 'refs/tags/v1.1.6', sourceSha]]);
  assert.equal(h.refs.get('v1.1.6'), sourceSha);
});

test('existing matching tags are accepted without mutation', async () => {
  const h = harness({ tags: { 'v1.1.6': sourceSha } });
  await h.publish();
  assert(!h.calls.some(c => c[0] === 'createRef'));
});

test('existing mismatching tags are refused without mutation', async () => {
  const h = harness({ tags: { 'v1.1.6': oldSha } });
  await assert.rejects(h.publish(), /Refusing to move/);
  assert.equal(h.refs.get('v1.1.6'), oldSha);
  assert(!h.calls.some(c => c[0] === 'createRef'));
});

test('concurrent matching creation is verified; mismatching creation is refused', async () => {
  await harness({ raceSha: sourceSha }).publish();
  const h = harness({ raceSha: oldSha });
  await assert.rejects(h.publish(), /Refusing to move/);
  assert.equal(h.refs.get('v1.1.6'), oldSha);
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
}

test('all platforms and changelog use the prepared SHA and tag creation stays behind the gate', () => {
  assert.equal((workflow.match(/ref: \$\{\{ needs\.prepare\.outputs\.source_sha \}\}/g) || []).length, 4);
  assert(!prepareScript.includes('createRef'));
  assert.match(workflow, /needs: \[prepare, windows, linux, macos\]/);
  const publishJob = workflow.slice(workflow.indexOf('\n  github-release:'));
  assert(publishJob.indexOf('Create update manifest') < publishJob.indexOf('Create or verify release tag'));
  assert(publishJob.indexOf('Create or verify release tag') < publishJob.indexOf('Create or update GitHub Release'));
});

test('development builds keep manual triggers, platform artifacts and complete pre-release publishing', () => {
  assert.match(developmentWorkflow, /\n  workflow_dispatch:\n/);
  assert.match(developmentWorkflow, /default: all\n/);
  for (const platform of ['windows', 'linux', 'macos']) {
    const job = developmentWorkflow.match(new RegExp(`\\n  ${platform}:\\n[\\s\\S]*?(?=\\n  [\\w-]+:|$)`))?.[0];
    assert(job, `${platform} must keep its development build job`);
    assert.match(job, new RegExp(`if: inputs.platform == 'all' \\|\\| inputs.platform == '${platform}'`));
    assert.match(job, /needs: prepare/);
    assert.match(job, /actions\/upload-artifact@/);
    assert.match(job, /retention-days: 7/);
  }
  const publishJob = developmentWorkflow.slice(developmentWorkflow.indexOf('\n  publish:'));
  assert.match(publishJob, /needs: \[prepare, windows, linux, macos\]/);
  assert.match(publishJob, /if: \$\{\{ inputs\.platform == 'all' && \(github\.ref_name == 'dev' \|\| github\.ref_name == 'develop' \|\| startsWith\(github\.ref_name, 'dev\/'\)\) \}\}/);
  assert.match(publishJob, /ref: \$\{\{ github\.sha \}\}/);
  assert(publishJob.indexOf('Check out release workspace') < publishJob.indexOf('actions/download-artifact@'));
  assert.match(publishJob, /sha256sum \* > SHA256SUMS\.txt/);
  assert.match(publishJob, /gh release create "\$RELEASE_TAG" artifacts\/\*/);
  assert.match(publishJob, /--target "\$GITHUB_SHA"/);
  assert.match(publishJob, /--prerelease/);
});

test('development workflow does not require or generate changelog entries or automatic notes', () => {
  assert.doesNotMatch(developmentWorkflow, /CHANGELOG|Unreleased|未发布|generate-development-notes|--notes-file|--generate-notes|git log/i);
  assert.match(developmentWorkflow, /--arg body ""/);
  assert.match(developmentWorkflow, /--arg body_en ""/);
  const regressions = readFileSync(new URL('../.github/workflows/cross-platform.yml', import.meta.url), 'utf8');
  assert.doesNotMatch(regressions, /test_generate_development_notes/);
  assert.match(regressions, /node --test scripts\/test-release-workflow\.mjs/);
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

for (const changelogState of ['missing', 'mismatched']) {
  test(`development manifest and mocked release publish with ${changelogState} changelogs`, t => {
    const root = mkdtempSync(join(tmpdir(), 'libzora-development-workflow-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const artifacts = join(root, 'artifacts');
    const bin = join(root, 'bin');
    mkdirSync(artifacts);
    mkdirSync(bin);
    const version = '1.1.9-dev.4';
    const names = [`Libzora-${version}-win-x64-setup.exe`, `Libzora-${version}-win-x64.zip`,
      `Libzora-${version}-osx-arm64.dmg`, `Libzora-${version}-osx-x64.dmg`,
      `libzora_${version}_amd64.deb`, `libzora_${version}_arm64.deb`, 'SHA256SUMS.txt'];
    for (const name of names) writeFileSync(join(artifacts, name), 'fixture');
    if (changelogState === 'mismatched') {
      writeFileSync(join(root, 'CHANGELOG.md'), '## 未发布\n- Must not be published\n## 1.1.9\n- Not a development note\n');
      writeFileSync(join(root, 'CHANGELOG.en.md'), 'No matching sections');
    }
    // Portable stat adapter and a local gh recorder: no real GitHub API or release is used.
    const shebang = `#!${process.execPath}\n`;
    writeFileSync(join(bin, 'stat'), shebang + `const { statSync } = require('node:fs');\nif (process.argv[2] !== '-c%s') process.exit(1);\nconsole.log(statSync(process.argv[3]).size);\n`, { mode: 0o755 });
    const recording = join(root, 'gh-arguments.json');
    writeFileSync(join(bin, 'gh'), shebang + `require('node:fs').writeFileSync(process.env.GH_RECORDING, JSON.stringify(process.argv.slice(2)));\n`, { mode: 0o755 });
    const env = { ...process.env, PATH: `${bin}:${process.env.PATH}`, DEV_VERSION: version,
      RELEASE_TAG: `v${version}`, GITHUB_REPOSITORY: 'example/app', GITHUB_SHA: sourceSha,
      GH_TOKEN: 'fixture-only', GH_RECORDING: recording, RUNNER_TEMP: root };
    const run = step => {
      const result = spawnSync('bash', ['-c', scriptFor(step, developmentWorkflow, 'run', 10)],
        { cwd: root, env, encoding: 'utf8' });
      assert.equal(result.status, 0, result.stderr || result.error?.message);
    };
    run('Create update manifest');
    const manifest = JSON.parse(readFileSync(join(artifacts, 'update-manifest.json'), 'utf8'));
    assert.equal(manifest.tag_name, `v${version}`);
    assert.equal(manifest.body, '');
    assert.equal(manifest.body_en, '');
    assert.equal(manifest.prerelease, true);
    assert.equal(manifest.draft, false);
    assert.deepEqual(manifest.assets.map(asset => asset.name).sort(), names.sort());
    for (const asset of manifest.assets) {
      assert.equal(asset.browser_download_url, `https://github.com/example/app/releases/download/v${version}/${asset.name}`);
      assert.equal(asset.size, 7);
    }
    run('Create GitHub pre-release');
    const args = JSON.parse(readFileSync(recording, 'utf8'));
    assert.deepEqual(args.slice(0, 3), ['release', 'create', `v${version}`]);
    assert.equal(args[args.indexOf('--target') + 1], sourceSha);
    assert.equal(args[args.indexOf('--title') + 1], `Libzora v${version} (Development)`);
    assert(args.includes('--prerelease'));
    assert(!args.includes('--generate-notes'));
    assert(!args.includes('--notes-file'));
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

test('stable releases still read the prepared bilingual version sections for both update sources', () => {
  const notesScript = scriptFor('Generate detailed changelog', workflow, 'run', 10);
  assert.match(notesScript, /extract_release_section CHANGELOG\.md "\$changelog"/);
  assert.match(notesScript, /extract_release_section CHANGELOG\.en\.md "\$changelog_en"/);
  assert.match(notesScript, /tag="\$\{RELEASE_TAG#v\}"/);
  assert.match(notesScript, /<!-- libzora-release-notes:zh-CN -->/);
  assert.match(notesScript, /<!-- libzora-release-notes:en-US -->/);
  assert.match(workflow, /--rawfile body "\$RUNNER_TEMP\/libzora-release-notes\.md"/);
  assert.match(workflow, /--rawfile body_en "\$RUNNER_TEMP\/libzora-release-notes\.en\.md"/);
  assert.match(workflow, /--notes-file "\$RUNNER_TEMP\/libzora-release-notes\.md"/);
});

for (const [name, source] of [['Release', workflow], ['Development Build', developmentWorkflow]]) {
  test(`${name} update-manifest includes macOS DMG packages`, () => {
    const manifestStep = source.match(/- name: Create update manifest[\s\S]*?(?=\n      - name: )/)?.[0];
    assert(manifestStep, `${name} must retain its update manifest step`);
    assert.match(manifestStep, /-osx-arm64\.dmg/);
    assert.match(manifestStep, /-osx-x64\.dmg/);
  });
}

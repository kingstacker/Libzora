// Only the final, approved publisher may reserve a new tag. No updates or retries on conflicts.
module.exports = async function gate({ github, context, core }, reserve = false) {
  const { deployment, mode, version, ios_build: iosBuild = '' } = context.payload.inputs;
  const production = deployment === 'production';
  const stable = production || deployment === 'stable-beta';
  const branch = stable ? 'master' : 'dev';
  const tag = `v${version}`;
  if (context.eventName !== 'workflow_dispatch' || context.ref !== `refs/heads/${branch}` ||
      !['beta', 'production', 'stable-beta'].includes(deployment) || !['dry-run', 'package', 'publish'].includes(mode) ||
      !/^\d+\.\d+\.\d+(-dev\.[1-9]\d*)?$/.test(version) || stable === version.includes('-') ||
      !/^[0-9a-f]{40}$/.test(context.sha) || (reserve && mode !== 'publish')) {
    throw new Error('Invalid release request');
  }
  if (iosBuild && deployment === 'stable-beta') throw new Error('Stable Beta accounts are desktop only.');
  if (iosBuild && !/^[1-9][0-9]{0,8}$/.test(iosBuild)) throw new Error('Invalid iOS build number.');
  const { git, repos } = github.rest;
  const repo = context.repo;
  const head = await git.getRef({ ...repo, ref: `heads/${branch}` });
  if (head.data.object.sha !== context.sha) throw new Error('Branch advanced. Review and dispatch the new revision.');
  try {
    await git.getRef({ ...repo, ref: `tags/${tag}` });
    throw new Error('Tag already exists. Choose a new version.');
  } catch (error) {
    if (error.status !== 404) throw error;
  }
  const releases = await github.paginate(repos.listReleases, { ...repo, per_page: 100 });
  if (releases.some(r => r.tag_name.replace(/^v/, '') === version)) throw new Error('Release or draft already exists.');
  const { data: latest } = await repos.getLatestRelease(repo);
  if (latest.draft || latest.prerelease || !/^v?\d+\.\d+\.\d+$/.test(latest.tag_name)) throw new Error('Missing stable rollback release.');
  const previous = latest.tag_name.replace(/^v/, '');
  const base = version.split('-')[0];
  const compare = (a, b) => a.localeCompare(b, 'en', { numeric: true });
  if (compare(base, previous) <= 0 || releases.some(r => !r.draft && !r.prerelease &&
      /^v?\d+\.\d+\.\d+$/.test(r.tag_name) && compare(base, r.tag_name.replace(/^v/, '')) <= 0)) {
    throw new Error('Choose a version newer than all stable releases.');
  }
  if (stable) {
    let protectedEnvironment = false;
    try {
      const { data } = await repos.getEnvironment({ ...repo, environment_name: 'client-production' });
      // GitHub still pauses the publisher. Only the personal repository owner may approve,
      // including when that same account dispatched the build. Never trust a workflow input for identity.
      const owner = context.payload.repository?.owner;
      const rules = data.protection_rules?.filter(rule => rule.type === 'required_reviewers');
      const reviewers = rules?.[0]?.reviewers;
      protectedEnvironment = data.can_admins_bypass === false && owner?.type === 'User' &&
        Number.isSafeInteger(owner.id) && owner.id > 0 && rules?.length === 1 &&
        rules[0].prevent_self_review === false && Array.isArray(reviewers) && reviewers.length === 1 &&
        reviewers[0]?.type === 'User' && reviewers[0].reviewer?.id === owner.id;
    } catch (error) {
      if (mode === 'publish') throw error;
    }
    if (!protectedEnvironment) {
      const message = 'Require owner-only approval in client-production, allow self-review and disable admin bypass.';
      if (mode === 'publish') throw new Error(message);
      core.warning(message);
    }
    if (reserve && previous !== process.env.REVIEWED_ROLLBACK) throw new Error('Rollback release changed during review.');
  }
  if (!reserve) {
    if (iosBuild) {
      const command = `python3 -I scripts/package-ios.py --deployment ${deployment} --version ${version} ` +
        `--build ${iosBuild} --source ${context.sha}` + (production ? ` --rollback ${previous}` : '');
      await core.summary.addHeading('iOS 本机交接', 3).addCodeBlock(command, 'sh')
        .addRaw('上面的命令仅预检。核实构建号和签名后，在本机追加 `--out` 和仓库外新目录。' +
          (production ? '正式包另需确认计划摘要。' : '确认 Beta 容器的 Production schema 后还需追加 `--beta-schema-confirmed`。'))
        .write();
    }
    core.setOutput('rollback', previous);
    return;
  }
  if (tag !== process.env.RELEASE_TAG || context.sha !== process.env.RELEASE_SOURCE_SHA) throw new Error('Reviewed source changed.');
  await git.createRef({ ...repo, ref: `refs/tags/${tag}`, sha: context.sha });
  const created = await git.getRef({ ...repo, ref: `tags/${tag}` });
  if (created.data.object.sha !== context.sha) throw new Error('Reserved tag does not match reviewed source.');
};

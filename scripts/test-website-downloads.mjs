import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';
import test from 'node:test';

const source = readFileSync(new URL('../website/app.js', import.meta.url), 'utf8');
const html = readFileSync(new URL('../website/index.html', import.meta.url), 'utf8');
const snapshotPath = fileURLToPath(new URL('../website/_release.json', import.meta.url));
const snapshot = JSON.parse(readFileSync(snapshotPath, 'utf8'));
const releasePage = 'https://github.com/kingstacker/Libzora/releases/latest';

function element(attributes = {}) {
  const attrs = new Map(Object.entries(attributes));
  const classes = new Set();
  return {
    dataset: { downloadKey: attrs.get('data-download-key'), backupKey: attrs.get('data-backup-key') },
    textContent: '',
    get href() { return attrs.get('href'); },
    set href(value) { attrs.set('href', value); },
    getAttribute: name => attrs.get(name) ?? null,
    setAttribute: (name, value) => attrs.set(name, value),
    removeAttribute: name => attrs.delete(name),
    classList: { add: name => classes.add(name), remove: name => classes.delete(name), contains: name => classes.has(name) },
  };
}

function harness() {
  const backups = [];
  const links = [...html.matchAll(/<a\b([^>]*)>/g)].map(([, tag]) => {
    const attributes = Object.fromEntries([...tag.matchAll(/([\w-]+)="([^"]*)"/g)].map(([, key, value]) => [key, value]));
    if (attributes['data-backup-key']) backups.push(element(attributes));
    return attributes['data-download-key'] ? element(attributes) : null;
  }).filter(Boolean);
  const nodes = new Map(['latest-version', 'release-published', 'release-status'].map(id => [`#${id}`, element()]));
  for (const key of new Set(links.map(link => link.dataset.downloadKey))) {
    nodes.set(`[data-file-meta="${key}"]`, element());
  }
  const document = {
    addEventListener() {},
    querySelector: selector => nodes.get(selector) ?? null,
    querySelectorAll: selector => selector === '[data-download-key]' ? links : selector === '[data-backup-key]' ? backups : [],
  };
  const context = vm.createContext({ document, navigator: {}, window: { location: { hash: '' } }, snapshot });
  vm.runInContext(source, context);
  return { context, links, backups, nodes, run: code => vm.runInContext(code, context) };
}

function nextRelease() {
  const next = structuredClone(snapshot);
  const version = snapshot.tag_name.replace(/^v/, '');
  next.tag_name = 'v9.0.0';
  next.published_at = '2099-01-01T00:00:00Z';
  next.html_url = 'https://github.com/kingstacker/Libzora/releases/tag/v9.0.0';
  for (const asset of next.assets) {
    asset.name = asset.name.replace(version, '9.0.0');
    asset.browser_download_url = `https://github.com/kingstacker/Libzora/releases/download/v9.0.0/${asset.name}`;
  }
  return next;
}

function mockFetch(h, code) {
  h.context.calls = [];
  h.run(`fetchRelease = async (url) => { calls.push(url); ${code} };`);
}

test('the site links desktop installers and both source archives but not Linux tarballs', () => {
  const h = harness();
  h.context.release = snapshot;
  const keys = new Set(h.links.map(link => link.dataset.downloadKey));
  assert.equal(keys.size, 10);
  assert(!keys.has('mac-auto'), 'An unknown Mac architecture must not silently choose ARM64');
  const urls = new Set();
  for (const link of h.links) {
    h.context.key = link.dataset.downloadKey;
    const download = h.run('findReleaseDownload(key, release)');
    assert(download?.browser_download_url, link.dataset.downloadKey);
    assert.equal(link.href, download.browser_download_url, 'Static fallback must match the current snapshot');
    assert.equal(new URL(link.href).hostname, 'github.com');
    urls.add(link.href);
  }
  for (const asset of snapshot.assets) {
    const linuxArchive = /-linux-(x64|arm64)\.tar\.gz$/i.test(asset.name);
    assert.equal(urls.has(asset.browser_download_url), !linuxArchive, asset.name);
  }
  for (const extension of ['zip', 'tar.gz']) {
    assert(urls.has(`https://github.com/kingstacker/Libzora/archive/refs/tags/${snapshot.tag_name}.${extension}`));
  }
});

test('macOS matches DMG files and never confuses Intel with Apple Silicon', () => {
  const h = harness();
  assert.match(h.run('findReleaseAsset("mac-arm64", snapshot.assets).name'), /-osx-arm64\.dmg$/);
  assert.match(h.run('findReleaseAsset("mac-x64", snapshot.assets).name'), /-osx-x64\.dmg$/);
  assert.match(html, /<details class="platform-download" data-platform="macos" id="download-macos">/);
  assert.doesNotMatch(html, /<section class="section downloads"/);
  assert.doesNotMatch(html, /href="manual\/index.html"/);
  assert.equal((html.match(/id="downloads"/g) || []).length, 1);
});

test('Linux offers only .deb packages and distinguishes amd64 from ARM64', () => {
  const h = harness();
  assert.doesNotMatch(html, /linux-tar-|linuxTar(X64|Arm64)/);
  for (const language of ['zh-CN', 'zh-Hant', 'en-US']) {
    const copy = JSON.parse(readFileSync(new URL(`../website/i18n/${language}.json`, import.meta.url), 'utf8'));
    assert.equal(copy.heroPlatformLinuxNote, ".deb");
    assert.doesNotMatch(copy.linuxNote, /tar\.gz/);
    assert.match(copy.linuxDebX64, /Intel \/ AMD.*x64/);
    assert.match(copy.linuxDebArm64, /ARM64/);
  }
  assert.match(h.run('findReleaseAsset("linux-deb-x64", snapshot.assets).name'), /_amd64\.deb$/);
  assert.match(h.run('findReleaseAsset("linux-deb-arm64", snapshot.assets).name'), /_arm64\.deb$/);
});

test('rendered links, version, date, and missing-file state follow the release', () => {
  const h = harness();
  h.run('renderRelease(snapshot)');
  assert.equal(h.nodes.get('#latest-version').textContent, snapshot.tag_name);
  assert.equal(h.nodes.get('#release-published').getAttribute('datetime'), snapshot.published_at);
  for (const link of h.links) {
    assert(link.href);
    assert.equal(link.getAttribute('aria-disabled'), null);
    assert(!link.classList.contains('disabled'));
  }
  const missing = structuredClone(snapshot);
  missing.assets = missing.assets.filter(asset => !/-osx-arm64\.dmg$/.test(asset.name));
  h.context.missing = missing;
  h.run('renderRelease(missing)');
  const mac = h.links.find(link => link.dataset.downloadKey === 'mac-arm64');
  assert.equal(mac.href, undefined);
  assert.equal(mac.getAttribute('aria-disabled'), 'true');
  h.run('renderRelease(snapshot)');
  assert(mac.href.endsWith('-osx-arm64.dmg'));
  assert.equal(mac.getAttribute('aria-disabled'), null);
});

function mirroredSnapshot() {
  const release = structuredClone(snapshot);
  for (const file of release.assets) {
    if (file.name === 'update-manifest.json') continue;
    file.mirror_urls = [file.browser_download_url];
    file.browser_download_url = `https://dl.libzora.org/${release.tag_name}/${file.name}`;
  }
  return release;
}

test('verified direct links survive same-tag API refresh; each installer has a matching GitHub backup', async () => {
  const h = harness();
  h.context.direct = mirroredSnapshot();
  mockFetch(h, 'return url === "_release.json" ? direct : snapshot;');
  await h.run('loadLatestRelease()');
  assert.equal(h.backups.length, 6);
  for (const backup of h.backups) {
    const main = h.links.find(link => link.dataset.downloadKey === backup.dataset.backupKey);
    assert.equal(new URL(main.href).hostname, 'dl.libzora.org');
    assert.equal(backup.hidden, false);
    assert.equal(backup.href, main.href.replace('https://dl.libzora.org', 'https://github.com/kingstacker/Libzora/releases/download'));
  }
  assert.equal(new URL(h.links.find(l => l.dataset.downloadKey === 'checksums').href).hostname, 'dl.libzora.org');
  h.context.next = nextRelease();
  mockFetch(h, 'return url === "_release.json" ? direct : next;');
  await h.run('loadLatestRelease()');
  for (const link of h.links) assert(link.href.includes('github.com/') && link.href.includes('v9.0.0'));
  for (const backup of h.backups) assert(backup.hidden && !backup.href);
});

test('unverified or mismatched mirror pairs fall back to canonical GitHub links', () => {
  const h = harness();
  h.context.direct = mirroredSnapshot();
  for (const file of h.context.direct.assets) {
    if (file.name.endsWith('.deb')) file.browser_download_url = 'https://dl.libzora.org.invalid/fake';
    else file.mirror_urls = ['https://other.test/installer'];
  }
  h.run('renderRelease(direct)');
  for (const link of h.links) assert.equal(new URL(link.href).hostname, 'github.com');
  for (const backup of h.backups) assert(backup.hidden && !backup.href);
});

test('a newer GitHub release replaces a stale bundled snapshot', async () => {
  const h = harness();
  h.context.next = nextRelease();
  mockFetch(h, 'return url === "_release.json" ? snapshot : next;');
  await h.run('loadLatestRelease()');
  assert.equal(h.context.calls.length, 2);
  assert.equal(h.nodes.get('#latest-version').textContent, 'v9.0.0');
  for (const link of h.links) assert(link.href.includes('v9.0.0'), link.href);
});

test('GitHub rate limiting keeps working snapshot links and discloses cached data', async () => {
  const h = harness();
  mockFetch(h, 'if (url === "_release.json") return snapshot; throw new Error("HTTP 403");');
  await h.run('loadLatestRelease()');
  assert.equal(h.nodes.get('#latest-version').textContent, snapshot.tag_name);
  assert.equal(h.nodes.get('#release-status').dataset.i18n, 'releaseCached');
  for (const link of h.links) assert.equal(new URL(link.href).hostname, 'github.com');
});

test('an older API response cannot roll back a fresher bundled snapshot', async () => {
  const h = harness();
  h.context.older = { ...snapshot, tag_name: 'v0.1.0', published_at: '2000-01-01T00:00:00Z' };
  mockFetch(h, 'return url === "_release.json" ? snapshot : older;');
  await h.run('loadLatestRelease()');
  assert.equal(h.nodes.get('#latest-version').textContent, snapshot.tag_name);
  assert.equal(h.nodes.get('#release-status').dataset.i18n, 'releaseCached');
});

test('a missing snapshot still loads GitHub; total failure offers the Release page', async () => {
  const h = harness();
  mockFetch(h, 'if (url === "_release.json") throw new Error("HTTP 404"); return snapshot;');
  await h.run('loadLatestRelease()');
  assert.equal(h.nodes.get('#latest-version').textContent, snapshot.tag_name);
  const failed = harness();
  mockFetch(failed, 'throw new Error("offline");');
  await failed.run('loadLatestRelease()');
  assert.equal(failed.nodes.get('#release-status').dataset.i18n, 'releaseFallback');
  for (const link of failed.links) assert.equal(link.href, releasePage);
});

test('source archives require a valid immutable release tag', () => {
  const h = harness();
  for (const tag of ['', undefined, '../master', 'v1.0.0?redirect=evil']) {
    h.context.invalid = { ...snapshot, tag_name: tag };
    assert.equal(h.run('findReleaseDownload("source-zip", invalid)'), undefined);
  }
});

test('the hero keeps four actual macOS captures distinct from the illustrated guide', () => {
  const pictures = [...html.matchAll(/<picture>([\s\S]*?)<\/picture>/g)].map(match => match[1]);
  assert.equal(pictures.length, 4);
  for (const [index, name] of ['library', 'reader', 'kindle', 'ai'].entries()) {
    assert(pictures[index].includes(`assets/${name}.png?v=edition2`));
    assert(pictures[index].includes(`assets/${name}.webp?v=edition2`));
    assert(pictures[index].includes(`data-src-zh="assets/${name}.png?v=edition2"`));
    assert(pictures[index].includes(`data-src-en="assets/${name}-en.png?v=edition2"`));
    assert(pictures[index].includes(`data-srcset-en="assets/${name}-en.webp?v=edition2"`));
    assert(!/Windows 布局|Windows-layout/.test(pictures[index]));
  }
  assert(!html.includes('desktopPreviewCaption'));
  assert.match(source, /function applyLocalizedImages\(\)/);
  assert.match(source, /element\.srcset = localizedSourceSet/);
});

test('retired user manual pages and images are absent', () => {
  assert.equal(existsSync(new URL('../website/manual/', import.meta.url)), false);
  assert.equal(existsSync(new URL('../docs/manual/', import.meta.url)), false);
  const sitemap = readFileSync(new URL('../website/sitemap.xml', import.meta.url), 'utf8');
  assert(!sitemap.includes('/manual/'));
});

test('the no-JavaScript build uses the same GitHub package URLs, never mirror URLs', () => {
  const script = fileURLToPath(new URL('./inject_website_noscript.py', import.meta.url));
  const result = spawnSync('python3', ['-I', '-c', [
    'import importlib.util,json,sys',
    'spec=importlib.util.spec_from_file_location("noscript",sys.argv[1])',
    'module=importlib.util.module_from_spec(spec)',
    'spec.loader.exec_module(module)',
    'print(module.build_block(json.load(open(sys.argv[2],encoding="utf-8"))))',
  ].join('\n'), script, snapshotPath], { encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
  const urls = [...result.stdout.matchAll(/<li><a href="([^"]*)"/g)].map(([, url]) => url);
  const packages = snapshot.assets.filter(asset => /\.(exe|zip|dmg|deb)$/i.test(asset.name));
  assert.equal(urls.length, 6);
  assert.deepEqual(urls.sort(), packages.map(asset => asset.browser_download_url).sort());
  assert(!result.stdout.includes('libzora.org/dl/'));
});

test('international plan cards show correct preview pricing and no checkout', () => {
  const membership = html.match(/<section class="section membership"[\s\S]*?<\/section>/)?.[0];
  assert(membership);
  assert.match(membership, /id="region-tab-international"[\s\S]*?aria-selected="true"/);
  assert.match(membership, /id="region-panel-china"[^>]+hidden/);
  assert.deepEqual([...membership.matchAll(/data-membership-plan="([^"]+)"/g)].map(([, plan]) => plan),
    ['free', 'trial', 'pro', 'cloud', 'cloud-plus']);
  assert.doesNotMatch(membership, /34\.99|14 天|<a\b|<form\b/);
  for (const [plan, price, offer] of [
    ['pro', '39.99', '29.99'], ['cloud', '24.99', '19.99'], ['cloud-plus', '49.99', '39.99']
  ]) {
    const card = membership.split('data-membership-plan="' + plan + '"')[1].split('</article>')[0];
    assert(card.includes('class="plan-price">US$' + price));
    assert(card.includes('class="plan-offer"') && card.includes('US$' + offer));
  }
  assert.match(membership, /前 30 天/);
  assert.doesNotMatch(membership, /membershipPreviewCloudTraffic/);
  const entitlement = suffix => {
    const header = '<th scope="row" data-i18n="membershipPreview' + suffix + '">';
    assert(membership.includes(header), suffix);
    return [...membership.split(header)[1].split('</tr>')[0].matchAll(/<td class="(is-yes|is-no)">/g)].map(match => match[1]);
  };
  for (const key of ['ReadAloud', 'Tree']) {
    assert.deepEqual(entitlement(key), ['is-yes', 'is-yes', 'is-yes', 'is-yes', 'is-yes']);
  }
  for (const key of ['Sync', 'CustomTts', 'Companions', 'Colorful']) {
    assert.deepEqual(entitlement(key), ['is-no', 'is-yes', 'is-yes', 'is-yes', 'is-yes']);
  }
  assert.equal((membership.match(/data-i18n="membershipPreviewCloudPro"/g) || []).length, 2);
  assert.equal((membership.match(/membershipPreviewCloudContent"[^<]+<\/li>\s+<li data-i18n="membershipPreviewCloudPro"/g) || []).length, 2);
  assert.equal((membership.match(/data-i18n="membershipPreviewProCloudDuration"/g) || []).length, 2);
  assert.match(html, /data-i18n="membershipPreviewCloudFAQAnswer"/);
  const quota = membership.split('data-i18n="membershipPreviewCloudQuota"')[1].split('</tr>')[0];
  assert.match(membership, /data-i18n="membershipPreviewTrialCloud"[^>]*>[^<]*\b1 GB\b/);
  assert.match(quota, /data-i18n="membershipPreviewTrialQuota"[^>]*>[^<]*\b1 GB\b.*\b5 GB\b.*\b20 GB\b/s);
  for (const locale of ['zh-CN', 'zh-Hant', 'en-US']) {
    const copy = JSON.parse(readFileSync(new URL(`../website/i18n/${locale}.json`, import.meta.url), 'utf8'));
    for (const key of ['membershipPreviewTrialCloud', 'membershipPreviewTrialQuota']) {
      assert.match(copy[key], /\b1 GB\b/, `${locale}: ${key}`);
    }
  }
  assert.equal((quota.match(/class="is-no"/g) || []).length, 2);
});

test('deferred locales use current membership copy, not their obsolete offers', async () => {
  const h = harness();
  h.context.fetch = async url => ({
    ok: true,
    json: async () => JSON.parse(readFileSync(new URL(`../website/${url}`, import.meta.url), 'utf8')),
  });
  const english = await h.run('loadTranslations("en-US")');
  const japanese = await h.run('loadTranslations("ja-JP")');
  const simplifiedChinese = await h.run('loadTranslations("zh-CN")');
  for (const key of Object.keys(english).filter(key => key.startsWith('membershipPreview'))) {
    assert.equal(japanese[key], english[key], key);
    assert.notEqual(simplifiedChinese[key], english[key], key);
  }
  assert.notEqual(japanese.regionInternational, english.regionInternational);
  assert.equal(japanese.linuxNote, english.linuxNote);
  assert.equal(japanese.heroPlatformLinuxNote, ".deb");
});

test('the feature guide has localized desktop and iOS previews, illustrations and language fallbacks', async () => {
  const guide = html.split('id="features"')[1]?.split('</section>')[0];
  assert(guide);
  assert.doesNotMatch(guide, /<picture\b/);
  const buttons = [...guide.matchAll(/<button\b([^>]*)>\s*<img\b([^>]*)>\s*<\/button>/g)];
  const screens = ['library', 'reader', 'kindle', 'ai', 'ios-reader', 'ios-library', 'ios-companion'];
  assert.equal(buttons.length, screens.length);
  screens.forEach((screen, index) => {
    const [, button, image] = buttons[index];
    const ios = screen.startsWith('ios-');
    if (ios) assert.match(button, /class="ios-device-frame"/);
    else assert(button.includes(`data-gallery-index="${index}"`), screen);
    assert.match(image, /data-i18n-alt="[^"]+"/);
    for (const lang of ['zh', 'en']) {
      const file = `assets/${screen}${lang === 'en' ? '-en' : ''}${ios ? '' : '-1024'}.webp`;
      const url = ios ? file : `${file}?v=edition2`;
      assert(image.includes(`data-src-${lang}="${url}"`), url);
      if (lang === 'zh') assert(image.includes(` src="${url}"`), url);
      assert(existsSync(new URL(`../website/${file}`, import.meta.url)), file);
    }
  });
  const names = [...guide.matchAll(/src="assets\/guide\/(\w+)\.svg"/g)].map(match => match[1]);
  assert.deepEqual(names, ['speech', 'companion', 'privacy']);
  assert(guide.indexOf('assets/ios-companion.webp') < guide.indexOf('assets/guide/speech.svg'));
  for (const name of names) {
    const svg = readFileSync(new URL(`../website/assets/guide/${name}.svg`, import.meta.url), 'utf8');
    assert.match(svg, /<svg.*viewBox="0 0 640 360"/s);
    assert.doesNotMatch(svg, /<script|<foreignObject|href=/i);
  }
  const h = harness();
  h.context.fetch = async url => ({
    ok: true,
    json: async () => JSON.parse(readFileSync(new URL(`../website/${url}`, import.meta.url), 'utf8')),
  });
  const english = await h.run('loadTranslations("en-US")');
  const japanese = await h.run('loadTranslations("ja-JP")');
  const chinese = await h.run('loadTranslations("zh-CN")');
  const traditional = await h.run('loadTranslations("zh-Hant")');
  for (const [, key] of guide.matchAll(/data-i18n(?:-alt|-label)?="([^"]+)"/g)) {
    for (const copy of [english, chinese, traditional]) assert(copy[key]?.trim(), key);
  }
  for (const key of Object.keys(english).filter(key => key.startsWith('featureGuide'))) {
    assert.equal(japanese[key], english[key], key);
    assert.notEqual(chinese[key], english[key], key);
    assert.notEqual(traditional[key], english[key], key);
  }
});


test('website generation only embeds the changelog for the published stable snapshot', () => {
  const script = fileURLToPath(new URL('./generate_website_changelog.py', import.meta.url));
  const result = spawnSync('python3', ['-I', '-c', [
    'import runpy,sys',
    'module = runpy.run_path(sys.argv[1])',
    'print(module["render_index"]()[0])',
  ].join('\n'), script], { encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
  const notes = result.stdout.split('<!-- changelog-generated:start -->')[1]
    ?.split('<!-- changelog-generated:end -->')[0];
  assert(notes, 'Expected a generated changelog block');
  const versions = [...notes.matchAll(/class="label-num">(v[^<]*)</g)].map(match => match[1]);
  assert.deepEqual(versions, [snapshot.tag_name]);
  assert.deepEqual(html.split('<!-- changelog-generated:start -->')[1]
    ?.split('<!-- changelog-generated:end -->')[0], notes, 'The source preview must show the same snapshot');
});

test('Telegram and support email have exact direct destinations and three localized labels', () => {
  for (const [ref, title] of [
    ['https://t.me/LibzoraCommunity', '@LibzoraCommunity'],
    ['mailto:support@libzora.org', 'support@libzora.org'],
  ]) {
    const link = html.split('<a class="contact-card" href="' + ref + '"')[1]?.split('</a>')[0];
    assert(link, ref);
    assert(link.includes(title));
    for (const lang of ['zh-CN', 'zh-Hant', 'en']) assert(link.includes('lang="' + lang + '"'));
    if (ref.startsWith('https:')) assert(link.includes('rel="noopener noreferrer"'));
  }
});

test('privacy copy distinguishes server operations, prior client sampling, and conditional Apple consent', () => {
  const privacy = readFileSync(new URL('../website/privacy.html', import.meta.url), 'utf8');
  assert.doesNotMatch(privacy, /客户端性能样本|分享官方云性能数据|Optional client performance samples|Share Libzora Cloud performance data|用戶端效能樣本|分享官方雲端效能資料/i);
  for (const [operations, title, condition, decision, withdrawal] of [
    ['官方云运行统计。', '可选的 Apple 退款审核信息。', /如果此功能已开放.*?明确同意.*?Apple 请求.*?可核实/, /最终由 Apple 决定/, /撤回后不会发起新的提交/],
    ['Libzora Cloud operations.', 'Optional Apple refund review information.', /If this feature is available.*?explicitly opt in.*?Apple requests.*?verify/, /Apple makes the final decision/, /Withdrawing stops new submissions/],
    ['官方雲端運作統計。', '選用的 Apple 退款審核資訊。', /如果此功能已開放.*?明確同意.*?Apple 要求.*?可核實/, /最終由 Apple 決定/, /撤回後不會發起新的提交/],
  ]) {
    const copy = privacy.split('<strong>' + title + '</strong>')[1]?.split('</p>')[0];
    assert(privacy.includes('<strong>' + operations + '</strong>'));
    assert(copy, title);
    assert.match(copy, condition);
    assert.match(copy, decision);
    assert.match(copy, withdrawal);
  }
});

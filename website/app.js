const REPOSITORY = "kingstacker/Libzora";
const RELEASE_PAGE = `https://github.com/${REPOSITORY}/releases/latest`;
const RELEASE_API = `https://api.github.com/repos/${REPOSITORY}/releases/latest`;
const SITE_RELEASE_JSON = "_release.json";

const LANGUAGE_CODES = ["zh-CN", "zh-Hant", "en-US", "ja-JP", "de-DE", "fr-FR", "ko-KR", "es-ES", "it-IT", "pt-BR"];
const DEFAULT_LANGUAGE = "zh-CN";
const LANGUAGE_STORAGE_KEY = "libzora-site-language";
const translationCache = new Map();
let currentCopy = {};


const assetMatchers = {
  "windows-installer": /-win-x64-setup\.exe$/i,
  "windows-portable": /-win-x64-portable\.zip$/i,
  "linux-deb-x64": /_amd64\.deb$/i,
  "linux-deb-arm64": /_arm64\.deb$/i,
  "mac-arm64": /-osx-arm64\.dmg$/i,
  "mac-x64": /-osx-x64\.dmg$/i,
  checksums: /^SHA256SUMS\.txt$/i,
  "update-manifest": /^update-manifest\.json$/i
};

let currentLanguage = DEFAULT_LANGUAGE;
let latestRelease = null;
let releaseFailed = false;

function normalizeLanguage(language) {
  const code = String(language || "").trim().replace("_", "-");
  if (code === "zh" || code === "zh-CN" || code === "zh-Hans") return "zh-CN";
  if (/^zh-(TW|HK|MO)$/i.test(code) || code === "zh-Hant") return "zh-Hant";
  if (code === "en" || code === "en-US") return "en-US";
  return LANGUAGE_CODES.includes(code) ? code : "";
}

function matchPreferredLanguage() {
  const requested = new URLSearchParams(window.location.search).get("lang");
  const fromUrl = normalizeLanguage(requested);
  if (fromUrl) return fromUrl;

  try {
    const stored = normalizeLanguage(window.localStorage.getItem(LANGUAGE_STORAGE_KEY));
    if (stored) return stored;
  } catch {
    // Local storage is optional.
  }

  const preferred = (navigator.languages && navigator.languages.length
    ? navigator.languages
    : [navigator.language || ""]).map(normalizeLanguage).filter(Boolean);
  return preferred[0] || DEFAULT_LANGUAGE;
}

function getStoredLanguage() {
  return matchPreferredLanguage();
}

async function loadTranslations(language) {
  if (translationCache.has(language)) return translationCache.get(language);
  try {
    const response = await fetch(`i18n/${language}.json?v=downloads4`, { cache: "no-cache" });
    if (response.ok) {
      const copy = await response.json();
      if (language !== "en-US" && (!copy.membershipPreviewTitle || !copy.featureGuideHeading || !copy.editionDesktop || !copy.editionBetaTitle)) {
        // Deferred language catalogs retain their existing translations. New
        // launch details and guides fall back to English until localized.
        const english = await loadTranslations("en-US");
        // Older catalogs still point visitors to Linux tarballs.
        if (!copy.editionDesktop) {
          copy.linuxNote = english.linuxNote;
          copy.heroPlatformLinuxNote = english.heroPlatformLinuxNote;
        }
        for (const [key, value] of Object.entries(english)) {
          if ((key.startsWith("membershipPreview") || key.startsWith("featureGuide") || key.startsWith("edition")) && !copy[key]) copy[key] = value;
        }
      }
      translationCache.set(language, copy);
      return copy;
    }
  } catch {
    // Fall back to English below.
  }
  if (language !== "en-US") return loadTranslations("en-US");
  return {};
}

function applyChangelogLanguage() {
  const preferredLanguage = currentLanguage.startsWith("zh") ? "zh" : "en";
  const preferredCopy = currentLanguage === "zh-Hant" ? "zh-Hant" : preferredLanguage;
  document.querySelectorAll("[data-changelog-item]").forEach((item) => {
    const variants = Array.from(item.querySelectorAll("[data-changelog-lang]"));
    if (variants.length === 0) return;
    const preferred = variants.find((variant) => variant.dataset.changelogLang === preferredCopy)
      || variants.find((variant) => variant.dataset.changelogLang === preferredLanguage);
    const fallback = variants.find((variant) => variant.dataset.changelogLang === "zh") || variants[0];
    variants.forEach((variant) => {
      variant.hidden = variant !== (preferred || fallback);
    });
  });

  document.querySelectorAll("[data-changelog-link]").forEach((link) => {
    link.href = preferredLanguage === "en"
      ? "https://github.com/kingstacker/Libzora/blob/master/CHANGELOG.en.md"
      : "https://github.com/kingstacker/Libzora/blob/master/CHANGELOG.md";
  });
}

function applyLocalizedImages() {
  const languageSuffix = currentLanguage.startsWith("zh") ? "Zh" : "En";
  document.querySelectorAll("[data-src-zh], [data-src-en]").forEach((element) => {
    const localizedSource = element.dataset[`src${languageSuffix}`];
    if (localizedSource) element.src = localizedSource;
  });
  document.querySelectorAll("[data-srcset-zh], [data-srcset-en]").forEach((element) => {
    const localizedSourceSet = element.dataset[`srcset${languageSuffix}`];
    if (localizedSourceSet) element.srcset = localizedSourceSet;
  });
}

async function applyLanguage(language, { persist = true } = {}) {
  const requested = normalizeLanguage(language) || DEFAULT_LANGUAGE;
  currentLanguage = requested;
  const translations = await loadTranslations(requested);
  if (currentLanguage !== requested) return;
  currentCopy = translations;
  const copy = currentCopy;

  document.documentElement.lang = currentLanguage;
  document.querySelectorAll("[data-i18n]").forEach((element) => {
    const key = element.dataset.i18n;
    if (copy[key]) element.textContent = copy[key];
  });
  document.querySelectorAll("[data-changelog-date]").forEach((element) => {
    const date = formatReleaseDate(element.dataset.changelogDate);
    if (date) element.textContent = date;
  });
  document.querySelectorAll("[data-i18n-alt]").forEach((element) => {
    const key = element.dataset.i18nAlt;
    if (copy[key]) element.alt = copy[key];
  });
  document.querySelectorAll("[data-i18n-label]").forEach((element) => {
    const key = element.dataset.i18nLabel;
    if (copy[key]) element.setAttribute("aria-label", copy[key]);
  });
  applyLocalizedImages();
  applyChangelogLanguage();

  const languageSelect = document.querySelector("#language-select");
  if (languageSelect) languageSelect.value = currentLanguage;
  syncLanguagePicker();

  if (copy.pageTitle) document.title = copy.pageTitle;
  if (copy.metaDescription) {
    document.querySelector('meta[name="description"]')?.setAttribute("content", copy.metaDescription);
  }

  document.querySelectorAll("[data-legal-link]").forEach(link => {
    link.search = new URLSearchParams({ lang: currentLanguage });
  });
  if (!persist) return;
  const url = new URL(window.location.href);
  url.searchParams.set("lang", currentLanguage);
  window.history.replaceState(null, "", url);
  try {
    window.localStorage.setItem(LANGUAGE_STORAGE_KEY, currentLanguage);
  } catch {
    // Local storage is optional.
  }
}

function setStatus(key) {
  const status = document.querySelector("#release-status");
  if (!status) return;
  status.dataset.i18n = key;
  status.textContent = currentCopy[key] || key;
}

function resyncHashTarget() {
  let id;
  try { id = decodeURIComponent(window.location.hash.slice(1)); }
  catch { return; }
  if (!id) return;

  const target = document.getElementById(id);
  if (!target) return;

  window.requestAnimationFrame(() => {
    const headerHeight = document.querySelector(".site-header")?.getBoundingClientRect().height || 0;
    const targetTop = target.getBoundingClientRect().top + window.scrollY;
    window.scrollTo({ top: Math.max(0, targetTop - headerHeight - 16), behavior: "auto" });
  });
}

function formatBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return "";
  const units = ["B", "KB", "MB", "GB"];
  let value = bytes;
  let index = 0;
  while (value >= 1000 && index < units.length - 1) {
    value /= 1000;
    index += 1;
  }
  return `${value.toFixed(index === 0 ? 0 : 1)} ${units[index]}`;
}

function formatReleaseDate(value) {
  if (!value) return "";
  const date = /^\d{4}-\d{2}-\d{2}$/.test(value)
    ? new Date(`${value}T12:00:00`)
    : new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  return date.toLocaleDateString(currentLanguage, {
    year: "numeric",
    month: "short",
    day: "numeric"
  });
}

function setFallbackLinks() {
  releaseFailed = true;
  renderBackups(null);
  // The checked-in highlights are still valid if both release endpoints fail.
  const versionElement = document.querySelector("#latest-version");
  if (versionElement) {
    versionElement.removeAttribute("data-i18n");
    versionElement.textContent = currentCopy.releaseUnavailable;
  }
  document.querySelectorAll("[data-download-key]").forEach((link) => {
    link.href = RELEASE_PAGE;
    link.classList.remove("disabled");
    link.removeAttribute("aria-disabled");
  });
  document.querySelectorAll("[data-file-meta]").forEach((element) => {
    element.removeAttribute("data-i18n");
    element.textContent = currentCopy.openReleasePage || "";
  });
  document.querySelectorAll(".release-download [data-release-link]").forEach((link) => {
    link.href = RELEASE_PAGE;
  });
  setStatus("releaseFallback");
  resyncHashTarget();
}

function detectPlatform() {
  const platform = (navigator.userAgentData?.platform || navigator.platform || navigator.userAgent || "").toLowerCase();
  if (/android/i.test(navigator.userAgent) || platform.includes("android")) return "android";
  if (platform.includes("mac") && navigator.maxTouchPoints > 1) return "ios";
  if (platform.includes("iphone") || platform.includes("ipad") || platform.includes("ios")) return "ios";
  if (platform.includes("win")) return "windows";
  if (platform.includes("mac")) return "macos";
  if (platform.includes("linux")) return "linux";
  return null;
}

function findReleaseAsset(key, assets) {
  const matcher = assetMatchers[key];
  return matcher ? assets.find((item) => matcher.test(item.name || "")) : undefined;
}

function findReleaseDownload(key, release) {
  const extension = { "source-zip": "zip", "source-tar": "tar.gz" }[key];
  if (extension) {
    const tag = release.tag_name;
    if (typeof tag !== "string" || !/^v?\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(tag)) return undefined;
    return { browser_download_url: `https://github.com/${REPOSITORY}/archive/refs/tags/${encodeURIComponent(tag)}.${extension}` };
  }
  const asset = findReleaseAsset(key, Array.isArray(release.assets) ? release.assets : []);
  const tag = release.tag_name;
  if (!asset || !/^v\d+\.\d+\.\d+$/.test(tag) || !/^[\w-][\w.-]*$/.test(asset.name)) return undefined;
  const github = `https://github.com/${REPOSITORY}/releases/download/${tag}/${asset.name}`;
  const direct = `https://dl.libzora.org/${tag}/${asset.name}`;
  // Never guess mirror readiness from the tag or follow arbitrary mirror URLs.
  const mirrored = asset.browser_download_url === direct && Array.isArray(asset.mirror_urls)
    && asset.mirror_urls.includes(github);
  return { name: asset.name, size: asset.size, browser_download_url: mirrored ? direct : github,
    backup: mirrored ? github : undefined };
}

function renderBackups(release) {
  document.querySelectorAll("[data-backup-key]").forEach(link => {
    const asset = release && findReleaseDownload(link.dataset.backupKey, release);
    link.hidden = !asset?.backup;
    if (asset?.backup) {
      link.href = asset.backup;
      link.setAttribute("aria-label", `GitHub · ${asset.name}`);
    } else {
      link.removeAttribute("href");
      link.removeAttribute("aria-label");
    }
  });
}

function renderRelease(release) {
  releaseFailed = false;
  latestRelease = release;
  renderBackups(release);
  const versionElement = document.querySelector("#latest-version");
  const publishedElement = document.querySelector("#release-published");
  const highlightsDate = document.querySelector("#changelog-published");
  const highlights = document.querySelector("[data-release-highlights]");
  const version = release.tag_name || release.name || "";

  if (versionElement) versionElement.textContent = version;
  document.querySelectorAll("[data-version]").forEach(node => { node.textContent = version; });
  // Development notes can be ahead of the latest public installer.
  const notes = document.querySelector(".release-notes");
  const summary = document.querySelector(".release-summary");
  if (notes && summary) {
    const label = notes.querySelector(".changelog-entry .label-num")?.textContent.trim();
    const hasHighlights = highlights?.dataset.releaseHighlights === version;
    if (highlights) highlights.hidden = !hasHighlights;
    notes.hidden = hasHighlights || label !== version;
    summary.hidden = !notes.hidden;
  }
  for (const time of [publishedElement, highlightsDate]) {
    if (!time) continue;
    time.textContent = formatReleaseDate(release.published_at);
    if (release.published_at) time.setAttribute("datetime", release.published_at);
    else time.removeAttribute("datetime");
  }
  document.querySelectorAll("[data-release-link]").forEach((link) => {
    link.href = release.html_url || RELEASE_PAGE;
  });

  document.querySelectorAll("[data-download-key]").forEach((link) => {
    const key = link.dataset.downloadKey;
    const asset = findReleaseDownload(key, release);
    const meta = document.querySelector(`[data-file-meta="${key}"]`);
    if (asset?.browser_download_url) {
      link.href = asset.browser_download_url;
      link.classList.remove("disabled");
      link.removeAttribute("aria-disabled");
      if (meta) {
        meta.removeAttribute("data-i18n");
        meta.textContent = [formatBytes(asset.size), asset.name].filter(Boolean).join(" · ");
      }
    } else {
      link.removeAttribute("href");
      link.classList.add("disabled");
      link.setAttribute("aria-disabled", "true");
      if (meta) {
        meta.removeAttribute("data-i18n");
        meta.textContent = currentCopy.unavailable;
      }
    }
  });
  applyChangelogLanguage();

  setStatus("releaseLoaded");
  resyncHashTarget();
}

async function fetchRelease(url, options = {}) {
  const response = await fetch(url, { cache: "no-cache", ...options });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  const release = await response.json();
  if (!release || release.draft || release.prerelease || !/^v\d+\.\d+\.\d+$/.test(release.tag_name)
      || !Array.isArray(release.assets) || !release.assets.length) {
    throw new Error("Invalid release payload");
  }
  return release;
}

async function loadLatestRelease() {
  let hasRelease = Boolean(latestRelease);
  try {
    renderRelease(await fetchRelease(SITE_RELEASE_JSON));
    hasRelease = true;
  } catch {
    // A missing snapshot must not prevent fetching the latest GitHub release.
  }

  try {
    const release = await fetchRelease(RELEASE_API, {
      headers: { Accept: "application/vnd.github+json" }
    });
    const cachedDate = Date.parse(latestRelease?.published_at);
    const fetchedDate = Date.parse(release.published_at);
    if (hasRelease && release.tag_name === latestRelease.tag_name) {
      // A GitHub response for the same release must not erase verified direct links.
      setStatus("releaseLoaded");
    } else if (!hasRelease || !Number.isFinite(cachedDate) || fetchedDate > cachedDate) {
      renderRelease(release);
    } else {
      setStatus("releaseCached");
    }
  } catch {
    if (hasRelease) setStatus("releaseCached");
    else setFallbackLinks();
  }
}

// Match the complete inventory and URL pairs verified by scripts/public-updates.mjs.
// A valid development manifest alone does not authorize a public beta.
function matchesBetaManifest(release, tag) {
  const base = `https://github.com/${REPOSITORY}/releases`;
  if (release?.tag_name !== tag || release.draft !== false || release.prerelease !== true
      || typeof release.published_at !== "string" || !Number.isFinite(Date.parse(release.published_at))
      || release.html_url !== `${base}/tag/${tag}` || !Array.isArray(release.assets)) return false;

  const version = tag.slice(1);
  const names = new Set([
    ...["win-x64-setup.exe", "win-x64-portable.zip", "osx-arm64.dmg", "osx-x64.dmg",
      "linux-arm64.tar.gz", "linux-x64.tar.gz"].map(suffix => `Libzora-${version}-${suffix}`),
    `libzora_${version}_arm64.deb`, `libzora_${version}_amd64.deb`, "SHA256SUMS.txt", "update-manifest.json"
  ]);
  for (const asset of release.assets) {
    if (!names.delete(asset?.name) || !Number.isSafeInteger(asset.size) || asset.size <= 0) return false;
    const github = `${base}/download/${tag}/${asset.name}`;
    if (asset.browser_download_url === github && asset.mirror_urls === undefined) continue;
    if (asset.name === "update-manifest.json" || asset.browser_download_url !== `https://dl.libzora.org/${tag}/${asset.name}`
        || !Array.isArray(asset.mirror_urls) || asset.mirror_urls.length !== 1 || asset.mirror_urls[0] !== github) return false;
  }
  return names.size === 0;
}

async function loadPublicBeta() {
  const beta = document.querySelector("#beta");
  if (!beta) return;
  const { desktopTag: tag, testflightUrl } = beta.dataset;
  if (/^https:\/\/testflight\.apple\.com\/join\/[A-Za-z0-9]{8}$/.test(testflightUrl)) {
    const link = document.querySelector("#beta-ios");
    link.href = testflightUrl;
    link.hidden = false;
    document.querySelector("#beta-ios-pending").hidden = true;
  }

  if (!/^v(?:0|[1-9]\d{0,4})(?:\.(?:0|[1-9]\d{0,4})){2}-dev\.[1-9]\d{0,8}$/.test(tag)) return;
  let release;
  try {
    const response = await fetch("/update-manifest-dev.json", {
      cache: "no-store", mode: "same-origin", redirect: "error"
    });
    if (!response.ok) return;
    release = await response.json();
  } catch {
    // Never substitute the stable snapshot or another development build.
    return;
  }
  if (!matchesBetaManifest(release, tag)) return;
  for (const link of document.querySelectorAll("[data-beta-key]")) {
    const asset = findReleaseAsset(link.dataset.betaKey, release.assets);
    link.href = asset.browser_download_url;
    if (asset.mirror_urls) {
      const backup = link.nextElementSibling;
      backup.href = asset.mirror_urls[0];
      backup.setAttribute("aria-label", `GitHub · ${asset.name}`);
      backup.hidden = false;
    }
  }
  const version = document.querySelector("#beta-version");
  version.removeAttribute("data-i18n");
  version.textContent = tag;
  document.querySelector("#beta-files").hidden = false;
}

function syncLanguagePicker() {
  const select = document.querySelector("#language-select");
  const trigger = document.querySelector("#language-trigger");
  if (!select || !trigger) return;
  trigger.querySelector(".language-current").textContent = select.selectedOptions[0]?.textContent || "";
  trigger.setAttribute("aria-label", select.getAttribute("aria-label") || "");
  document.querySelectorAll("[data-language-option]").forEach(option => {
    option.setAttribute("aria-pressed", String(option.dataset.languageOption === select.value));
  });
}

function setupLanguagePicker() {
  const select = document.querySelector("#language-select");
  const header = document.querySelector(".site-header");
  if (!select || !header) return;

  // Keep the native select as the language source and a no-JS fallback.
  const trigger = document.createElement("button");
  trigger.type = "button";
  trigger.id = "language-trigger";
  trigger.className = "language-trigger";
  trigger.setAttribute("aria-expanded", "false");
  trigger.setAttribute("aria-controls", "language-panel");
  const current = document.createElement("span");
  current.className = "language-current";
  const arrow = document.createElement("span");
  arrow.className = "language-arrow";
  arrow.setAttribute("aria-hidden", "true");
  arrow.textContent = "↓";
  trigger.append(current, arrow);

  // Anchor the overlay to the trigger without adding a row to the header.
  const picker = document.createElement("div");
  picker.className = "language-picker";
  const panel = document.createElement("div");
  panel.id = "language-panel";
  panel.className = "language-panel";
  panel.hidden = true;
  const options = document.createElement("div");
  options.className = "language-options";
  panel.append(options);
  const close = (restoreFocus = false) => {
    panel.hidden = true;
    trigger.setAttribute("aria-expanded", "false");
    if (restoreFocus) trigger.focus();
  };
  const align = () => {
    const bounds = trigger.getBoundingClientRect();
    const offset = bounds.right - Math.min(document.documentElement.clientWidth - 16, Math.max(bounds.right, 310));
    panel.style.setProperty("--language-offset", `${offset}px`);
    panel.style.setProperty("--language-width", `${Math.max(0, bounds.right - offset - 16)}px`);
    panel.style.setProperty("--language-height", `${Math.max(0, window.innerHeight - bounds.bottom - 24)}px`);
  };
  const open = () => {
    document.querySelectorAll(".platform-download[open], .platform-picker[open]").forEach(menu => { menu.open = false; });
    document.querySelector("#main-nav")?.classList.remove("is-open");
    document.querySelector("#menu-toggle")?.setAttribute("aria-expanded", "false");
    panel.hidden = false;
    trigger.setAttribute("aria-expanded", "true");
    align();
  };

  Array.from(select.options).forEach(item => {
    const option = document.createElement("button");
    option.type = "button";
    option.className = "language-option";
    option.dataset.languageOption = item.value;
    option.lang = item.value;
    option.textContent = item.textContent;
    option.addEventListener("click", () => {
      select.value = item.value;
      select.dispatchEvent(new Event("change", { bubbles: true }));
      close(true);
    });
    options.append(option);
  });
  select.before(picker);
  picker.append(select, trigger, panel);
  select.hidden = true;
  syncLanguagePicker();

  trigger.addEventListener("click", () => panel.hidden ? open() : close());
  trigger.addEventListener("keydown", event => {
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    event.preventDefault();
    open();
    options.querySelector('[aria-pressed="true"]')?.focus();
  });
  options.addEventListener("keydown", event => {
    const items = Array.from(options.children);
    const index = items.indexOf(document.activeElement);
    let next;
    if (event.key === "ArrowDown") next = items[(index + 1) % items.length];
    else if (event.key === "ArrowUp") next = items[(index - 1 + items.length) % items.length];
    else if (event.key === "Home") next = items[0];
    else if (event.key === "End") next = items[items.length - 1];
    if (next) { event.preventDefault(); next.focus(); }
  });
  document.addEventListener("click", event => {
    if (!trigger.contains(event.target) && !panel.contains(event.target)) close();
  });
  document.addEventListener("focusin", event => {
    if (!trigger.contains(event.target) && !panel.contains(event.target)) close();
  });
  document.addEventListener("keydown", event => {
    if (event.key === "Escape" && !panel.hidden) { event.preventDefault(); close(true); }
  });
  window.addEventListener("resize", () => { if (!panel.hidden) align(); });
  // Responsive padding can settle after the window resize event.
  new ResizeObserver(() => { if (!panel.hidden) align(); }).observe(header.querySelector(".header-inner") || header);
  window.addEventListener("scroll", () => close(), { passive: true });
}

function setupNavigation() {
  const toggle = document.querySelector("#menu-toggle");
  const nav = document.querySelector("#main-nav");
  if (!toggle || !nav) return;

  const links = [...nav.querySelectorAll('a[href^="#"]')];
  const sections = links.map(link => document.querySelector(link.hash));
  let active = -1;
  const indicateSection = () => {
    const atEnd = Math.ceil(window.scrollY + innerHeight) >= document.documentElement.scrollHeight;
    const next = atEnd ? links.length - 1 : Math.max(0,
      sections.findLastIndex(section => section.getBoundingClientRect().top <= innerHeight * 0.3));
    if (active === next) return;
    links[active]?.removeAttribute("aria-current");
    links[next].setAttribute("aria-current", "location");
    active = next;
  };
  indicateSection();
  window.addEventListener("scroll", indicateSection, { passive: true });
  new ResizeObserver(indicateSection).observe(document.body);

  document.addEventListener("click", event => {
    if (!nav.contains(event.target) && !toggle.contains(event.target)) {
      nav.classList.remove("is-open");
      toggle.setAttribute("aria-expanded", "false");
    }
  });
  toggle.addEventListener("click", () => {
    const isOpen = nav.classList.toggle("is-open");
    toggle.setAttribute("aria-expanded", String(isOpen));
  });

  document.addEventListener("keydown", event => {
    if (event.key !== "Escape" || !nav.classList.contains("is-open")) return;
    nav.classList.remove("is-open");
    toggle.setAttribute("aria-expanded", "false");
    toggle.focus();
  });
  nav.querySelectorAll("a").forEach((link) => {
    link.addEventListener("click", () => {
      nav.classList.remove("is-open");
      toggle.setAttribute("aria-expanded", "false");
    });
  });
}

function setupQQGroupCopy() {
  const button = document.querySelector("#qq-group-copy");
  const status = document.querySelector("#qq-group-copy-status");
  if (!button || !status) return;

  let statusTimer;
  const showStatus = (message, isError = false) => {
    status.textContent = message;
    status.classList.toggle("is-error", isError);
    status.classList.add("is-visible");
    window.clearTimeout(statusTimer);
    statusTimer = window.setTimeout(() => {
      status.classList.remove("is-visible");
    }, 2400);
  };

  button.addEventListener("click", async () => {
    const copy = currentCopy;
    try {
      await navigator.clipboard.writeText("1109898894");
      button.classList.add("is-copied");
      window.setTimeout(() => button.classList.remove("is-copied"), 1800);
      showStatus(copy.qqGroupCopied);
    } catch {
      showStatus(copy.qqGroupCopyFailed, true);
    }
  });
}

function setupPlatformDownloads() {
  // Move the original links, not clones: release refreshes and the no-JS
  // fallback always refer to exactly one copy of each installer.
  const downloads = document.querySelector("#downloads");
  const picker = downloads.querySelector(".platform-picker");
  const list = picker.querySelector(".platform-list");
  const label = picker.querySelector("[data-i18n]");
  const platforms = [...downloads.querySelectorAll("[data-platform]")];
  const narrow = matchMedia("(max-width: 600px)");
  const detected = detectPlatform();
  function arrange() {
    const primary = !narrow.matches && platforms.find(item => item.dataset.platform === detected);
    picker.open = false;
    for (const item of platforms) {
      item.open = false;
      item.classList.toggle("is-recommended", item === primary);
      if (item === primary) picker.before(item);
      else list.append(item);
    }
    picker.classList.toggle("is-recommended", !primary);
    label.dataset.i18n = primary ? "editionOther" : "editionDesktop";
    label.textContent = currentCopy[label.dataset.i18n] || (primary ? "其他平台" : "下载桌面版");
    picker.hidden = false;
  }
  arrange();
  narrow.addEventListener("change", arrange);

  const menus = [picker, ...platforms, document.querySelector(".release-download")];
  const positionMenu = menu => {
    if (list.contains(menu)) return;
    const panel = menu.querySelector(".download-menu");
    panel.style.transform = "";
    const bounds = panel.getBoundingClientRect();
    const shift = Math.max(16 - bounds.left, Math.min(0, document.documentElement.clientWidth - 16 - bounds.right));
    panel.style.transform = `translateX(${shift}px)`;
  };
  menus.forEach(menu => menu.addEventListener("toggle", () => {
    if (!menu.open) return;
    menus.forEach(other => {
      if (!other.contains(menu) && !menu.contains(other)) other.open = false;
    });
    positionMenu(menu);
  }));
  window.addEventListener("resize", () => menus.filter(menu => menu.open).forEach(positionMenu));
  const closeOutside = event => menus.forEach(menu => {
    if (!menu.contains(event.target)) menu.open = false;
  });
  document.addEventListener("click", closeOutside);
  document.addEventListener("focusin", closeOutside);
  document.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    const menu = menus.findLast(item => item.open);
    if (menu) { menu.open = false; menu.querySelector("summary").focus(); }
  });
}

function setupMembershipRegions() {
  const tabs = Array.from(document.querySelectorAll("[data-region-tab]"));
  if (tabs.length === 0) return;

  // Tab pattern: one tab in the Tab order; arrows, Home and End move between tabs.
  const select = (tab, moveFocus) => {
    tabs.forEach((item) => {
      const selected = item === tab;
      item.setAttribute("aria-selected", String(selected));
      item.tabIndex = selected ? 0 : -1;
      const panel = document.getElementById(item.getAttribute("aria-controls"));
      if (panel) panel.hidden = !selected;
    });
    if (moveFocus) tab.focus();
  };

  tabs.forEach((tab, index) => {
    tab.addEventListener("click", () => select(tab, false));
    tab.addEventListener("keydown", (event) => {
      let next;
      if (event.key === "ArrowRight") next = tabs[(index + 1) % tabs.length];
      else if (event.key === "ArrowLeft") next = tabs[(index - 1 + tabs.length) % tabs.length];
      else if (event.key === "Home") next = tabs[0];
      else if (event.key === "End") next = tabs[tabs.length - 1];
      if (!next) return;
      event.preventDefault();
      select(next, true);
    });
  });
}

function setupJumpToDownloads() {
  const downloads = document.querySelector("#downloads");
  if (!downloads) return;
  document.querySelectorAll("[data-jump-downloads]").forEach(trigger => {
    trigger.addEventListener("click", event => {
      event.preventDefault();
      const reduced = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
      window.scrollTo({ top: 0, behavior: reduced ? "auto" : "smooth" });
      downloads.classList.remove("is-highlighted");
      void downloads.offsetWidth;
      downloads.classList.add("is-highlighted");
      const recommended = downloads.querySelector(".is-recommended > summary");
      window.setTimeout(() => recommended?.focus({ preventScroll: true }), reduced ? 0 : 420);
    });
  });
}

document.addEventListener("DOMContentLoaded", async () => {
  await applyLanguage(getStoredLanguage(), { persist: false });
  setupNavigation();
  setupPreview();
  setupQQGroupCopy();
  setupMembershipRegions();
  setupPlatformDownloads();
  setupJumpToDownloads();
  setupLanguagePicker();

  document.querySelector("#language-select")?.addEventListener("change", async (event) => {
    await applyLanguage(event.target.value);
    if (latestRelease) {
      const status = document.querySelector("#release-status")?.dataset.i18n;
      renderRelease(latestRelease);
      if (status === "releaseCached") setStatus(status);
    }
    else if (releaseFailed) setFallbackLinks();
    else resyncHashTarget();
  });

  window.addEventListener("hashchange", resyncHashTarget);
  loadLatestRelease();
  loadPublicBeta();
});

// Paper is the default. Apply an explicit choice before the first paint,
// including when following a link to a standalone legal page.
(() => {
  const key = 'libzora-site-theme';
  const root = document.documentElement;
  const setTheme = dark => {
    root.dataset.theme = dark ? 'dark' : 'light';
    document.querySelector('meta[name="theme-color"]').content = dark ? '#242521' : '#faf9f5';
  };
  try { setTheme(localStorage.getItem(key) === 'dark'); } catch { setTheme(false); }

  document.addEventListener('DOMContentLoaded', () => {
    const button = document.getElementById('theme-toggle');
    if (!button) return;
    button.hidden = false;
    button.setAttribute('aria-pressed', String(root.dataset.theme === 'dark'));
    button.addEventListener('click', () => {
      const dark = root.dataset.theme !== 'dark';
      setTheme(dark);
      button.setAttribute('aria-pressed', String(dark));
      try { localStorage.setItem(key, root.dataset.theme); } catch { /* Session only. */ }
    });
  });
})();

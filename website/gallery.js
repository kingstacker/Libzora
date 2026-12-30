// Keep the current page beneath the incoming page until it is decoded and opaque.
function setupPreview() {
  const pages = document.querySelector("#preview-pages");
  const selector = document.querySelector(".preview-selector");
  if (!pages || !selector) return;
  const buttons = [...selector.querySelectorAll("button")];
  const first = pages.querySelector("picture");
  const templates = document.querySelector("#preview-sources")?.content;
  const pictures = [first, ...Array.from(templates?.querySelectorAll("picture") || [])];
  if (!first || pictures.length !== buttons.length) return;

  const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
  const iosButtons = [...document.querySelectorAll('.ios-device-frame')];
  let shown = first;
  let shownIndex = 0;
  let pending = null;
  let animation = null;
  let backingPage = null;

  function settleAnimation() {
    animation?.classList.remove("is-entering");
    backingPage?.remove();
    animation = null;
    backingPage = null;
  }

  reducedMotion.addEventListener("change", () => {
    if (reducedMotion.matches) settleAnimation();
  });
  buttons.forEach((button, index) => {
    button.addEventListener("keydown", event => {
      if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
      event.preventDefault();
      const nextIndex = (index + (event.key === "ArrowRight" ? 1 : -1) + buttons.length) % buttons.length;
      buttons[nextIndex].focus();
      buttons[nextIndex].click();
    });
    button.addEventListener("click", async () => {
      pending?.remove();
      pending = null;
      if (shownIndex === index) return;

      const incoming = pictures[index].cloneNode(true);
      const previewImage = incoming.querySelector("img");
      const language = document.documentElement.lang;
      const suffix = language.startsWith("zh") ? "Zh" : "En";
      const source = incoming.querySelector("source");
      if (source?.dataset[`srcset${suffix}`]) source.srcset = source.dataset[`srcset${suffix}`];
      if (previewImage.dataset[`src${suffix}`]) previewImage.src = previewImage.dataset[`src${suffix}`];
      previewImage.alt = currentCopy[previewImage.dataset.i18nAlt] || previewImage.alt;
      previewImage.loading = "eager";
      previewImage.removeAttribute("fetchpriority");
      incoming.classList.add("is-loading");
      incoming.setAttribute("aria-hidden", "true");
      pending = incoming;
      pages.append(incoming);

      try {
        await previewImage.decode();
      } catch {
        incoming.remove();
        if (pending === incoming) pending = null;
        return;
      }
      if (pending !== incoming) return;
      pending = null;
      if (document.documentElement.lang !== language) {
        incoming.remove();
        return;
      }

      settleAnimation();
      const previous = shown;
      shown = incoming;
      shownIndex = index;
      previous.setAttribute("aria-hidden", "true");
      incoming.classList.remove("is-loading");
      incoming.removeAttribute("aria-hidden");
      buttons.forEach(item => item.setAttribute("aria-pressed", String(item === button)));
      if (reducedMotion.matches) {
        previous.remove();
        return;
      }
      backingPage = previous;
      animation = incoming;
      incoming.addEventListener("animationend", () => {
        if (animation === incoming) settleAnimation();
      }, { once: true });
      incoming.classList.add("is-entering");
    });
  });
  selector.hidden = false;

  const dialog = document.querySelector("#screenshot-lightbox");
  if (!dialog?.showModal) return;
  const image = dialog.querySelector("#lightbox-image");
  const caption = dialog.querySelector("#lightbox-caption");
  const stage = dialog.querySelector(".lightbox-stage");
  const desktop = pictures.map(pic => pic.querySelector("img"));
  const mobile = iosButtons.map(button => button.querySelector("img"));
  let gallery = desktop;
  let index = 0;

  function show(items, position) {
    gallery = items;
    index = position;
    const item = items[position];
    const suffix = document.documentElement.lang.startsWith("zh") ? "Zh" : "En";
    stage.classList.remove("is-zoomed");
    image.src = item.dataset[`src${suffix}`] || item.src;
    image.alt = currentCopy[item.dataset.i18nAlt] || item.alt;
    caption.textContent = image.alt;
    if (!dialog.open) dialog.showModal();
  }

  function step(delta) {
    show(gallery, (index + delta + gallery.length) % gallery.length);
  }

  pages.addEventListener("click", () => show(desktop, shownIndex));
  document.querySelector("#preview-zoom-btn")?.addEventListener("click", () => show(desktop, shownIndex));
  document.querySelectorAll("[data-gallery-index]").forEach(button => {
    button.addEventListener("click", () => show(desktop, Number(button.dataset.galleryIndex)));
  });
  iosButtons.forEach((button, i) => button.addEventListener("click", () => show(mobile, i)));
  dialog.querySelector("#lightbox-prev").addEventListener("click", () => step(-1));
  dialog.querySelector("#lightbox-next").addEventListener("click", () => step(1));
  dialog.querySelector("#lightbox-close").addEventListener("click", () => dialog.close());
  dialog.addEventListener("click", event => {
    if (event.target === dialog) dialog.close();
  });
  dialog.addEventListener("keydown", event => {
    if (event.key === "ArrowLeft") { event.preventDefault(); step(-1); }
    if (event.key === "ArrowRight") { event.preventDefault(); step(1); }
  });
  stage.addEventListener("click", event => {
    const rect = image.getBoundingClientRect();
    const x = event.detail ? (event.clientX - rect.left) / rect.width : 0.5;
    const y = event.detail ? (event.clientY - rect.top) / rect.height : 0.5;
    if (stage.classList.toggle("is-zoomed")) {
      stage.scrollLeft = x * image.clientWidth - stage.clientWidth / 2;
      stage.scrollTop = y * image.clientHeight - stage.clientHeight / 2;
    }
  });
}

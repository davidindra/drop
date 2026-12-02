// drop: the behavior of the web user interface (no framework; the CSP permits only this file).
(() => {
  "use strict";
  const csrf = document.querySelector('meta[name="drop-csrf"]')?.content ?? "";
  const lang = document.documentElement.lang || "en";

  // Translations: the layout puts the Czech dictionary into #drop-i18n (empty for English).
  let i18n = {};
  try { i18n = JSON.parse(document.getElementById("drop-i18n")?.textContent || "{}"); } catch { i18n = {}; }
  const fill = (s, args) => s.replace(/\{(\d)\}/g, (_, i) => String(args[i]));
  const t = (en, ...args) => fill(i18n.strings?.[en] ?? en, args);
  // English has two plural forms (1, other); Czech has three (1, 2-4, 5 and more).
  const plural = (n, one, other) => {
    const forms = i18n.plurals?.[one];
    const form = forms ? (n === 1 ? forms[0] : n >= 2 && n <= 4 ? forms[1] : forms[2]) : (n === 1 ? one : other);
    return fill(form, [n]);
  };
  const toastEl = document.querySelector(".toast");
  let toastTimer;
  const toast = (msg) => {
    if (!toastEl) return;
    toastEl.textContent = msg;
    toastEl.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => (toastEl.hidden = true), 2200);
  };

  // Times: ISO to the local time of the user.
  const fmt = new Intl.DateTimeFormat(lang, { dateStyle: "medium", timeStyle: "short" });
  for (const el of document.querySelectorAll("time[datetime]")) {
    const d = new Date(el.getAttribute("datetime"));
    if (!isNaN(d)) { el.textContent = fmt.format(d); el.title = d.toLocaleString(lang); }
  }

  // View statistics: the bar height comes from data-h (the CSP does not permit inline style attributes).
  for (const bar of document.querySelectorAll(".spark-bar[data-h]")) bar.style.height = Math.max(2, Number(bar.dataset.h)) + "%";

  // Copy: from an input (data-copy="#id") or a text (data-copy-text).
  const copy = async (text) => {
    try { await navigator.clipboard.writeText(text); }
    catch {
      const ta = Object.assign(document.createElement("textarea"), { value: text });
      document.body.append(ta); ta.select(); document.execCommand("copy"); ta.remove();
    }
    toast(t("The link is copied"));
  };
  for (const b of document.querySelectorAll("[data-copy]")) {
    b.addEventListener("click", () => { const i = document.querySelector(b.dataset.copy); i.select(); copy(i.value); });
  }
  for (const b of document.querySelectorAll("[data-copy-text]")) {
    b.addEventListener("click", (e) => { e.preventDefault(); copy(b.dataset.copyText); });
  }
  for (const i of document.querySelectorAll(".copyrow input[readonly]")) i.addEventListener("focus", () => i.select());

  // Confirm dangerous actions. Save the options immediately.
  for (const f of document.querySelectorAll("form[data-confirm]")) {
    f.addEventListener("submit", (e) => { if (!confirm(f.dataset.confirm)) e.preventDefault(); });
  }
  for (const c of document.querySelectorAll("[data-autosubmit-any]")) c.addEventListener("change", () => c.form.requestSubmit());
  for (const c of document.querySelectorAll("[data-autosubmit]")) {
    c.addEventListener("change", () => { if (c.value !== "") c.form.requestSubmit(); });
  }

  // Viewer: full screen for the iframe with the content.
  document.querySelector("[data-fullscreen]")?.addEventListener("click", () => document.querySelector(".vframe")?.requestFullscreen?.());

  // Viewer: ask for the current version each minute while the page is visible. If a newer version
  // exists, show a link next to the title. The link loads the page again with the new version.
  // With the automatic refresh (the button, or ?live=1), ask every 3 seconds and load the new version
  // immediately. This helps while an agent or "drop watch" uploads new versions of a site.
  const vnew = document.querySelector("[data-version-check]");
  const liveBtn = document.querySelector("[data-live]");
  if (vnew) {
    const shown = Number(vnew.dataset.version);
    const liveKey = "drop-live:" + (liveBtn?.dataset.live ?? "");
    const params = new URLSearchParams(location.search);
    let live = params.get("live") === "1";
    try { live ||= localStorage.getItem(liveKey) === "1"; } catch { /* no storage: the button still works for this page */ }
    let timer;
    const schedule = (ms) => { clearTimeout(timer); timer = setTimeout(check, ms); };
    const setLive = (on, tell) => {
      live = on;
      try { on ? localStorage.setItem(liveKey, "1") : localStorage.removeItem(liveKey); } catch { }
      if (liveBtn) { liveBtn.setAttribute("aria-pressed", String(on)); liveBtn.classList.toggle("on", on); }
      if (tell) toast(on ? t("A new version loads automatically") : t("The automatic load is off"));
      if (!on && params.has("live")) { params.delete("live"); history.replaceState(null, "", location.pathname + (params.size ? "?" + params : "")); }
      schedule(on ? 3000 : 60000);
    };
    async function check() {
      clearTimeout(timer);
      if (document.hidden) return;
      try {
        const res = await fetch(vnew.dataset.versionCheck, { cache: "no-store", credentials: "same-origin" });
        if (res.status === 404) return; // deleted or no access: stop
        if (res.ok) {
          const state = await res.json();
          if (state.version > shown) {
            if (live) { location.reload(); return; }
            vnew.querySelector("span").textContent = t("New version {0}", state.version);
            vnew.title = t("A newer version exists. Click to show it.");
            vnew.hidden = false;
          }
        }
      } catch { /* the network is not available; try again later */ }
      schedule(live ? 3000 : 60000);
    }
    liveBtn?.addEventListener("click", () => setLive(!live, true));
    setLive(live, false);
    document.addEventListener("visibilitychange", () => { if (!document.hidden) check(); });
  }

  // Mermaid diagrams in Markdown (```mermaid) and in .mmd files. The server gives the script URL only if the page has a diagram.
  const mermaidUrl = document.body.dataset.mermaid;
  const diagrams = [...document.querySelectorAll("code.language-mermaid")];
  if (mermaidUrl && diagrams.length) {
    const script = Object.assign(document.createElement("script"), { src: mermaidUrl });
    script.addEventListener("load", async () => {
      const dark = matchMedia("(prefers-color-scheme: dark)").matches;
      // "strict" removes HTML and click handlers from the diagram text.
      window.mermaid.initialize({ startOnLoad: false, securityLevel: "strict", theme: dark ? "dark" : "default" });
      let n = 0;
      for (const code of diagrams) {
        const pre = code.closest("pre") ?? code;
        try {
          const { svg } = await window.mermaid.render(`drop-mermaid-${n++}`, code.textContent);
          const box = Object.assign(document.createElement("div"), { className: "mermaid-diagram" });
          box.innerHTML = svg;
          pre.replaceWith(box);
        } catch (e) {
          pre.classList.add("mermaid-error");
          pre.title = t("The diagram has an error: {0}", e?.message ?? e);
        }
      }
    });
    document.head.append(script);
  }

  // The menu below the cogwheel: close it with a click outside or with Esc.
  for (const m of document.querySelectorAll("details[data-menu]")) {
    document.addEventListener("click", (e) => { if (m.open && !m.contains(e.target)) m.open = false; });
    document.addEventListener("keydown", (e) => { if (e.key === "Escape") m.open = false; });
    // a click into the content iframe does not get to the document; only the window loses the focus
    window.addEventListener("blur", () => { if (document.activeElement?.tagName === "IFRAME") m.open = false; });
  }
  // Hidden sections (upload of a new version): data-reveal shows them, data-hide hides them.
  const reveal = (sel) => {
    const el = document.querySelector(sel);
    if (!el) return;
    el.hidden = false;
    el.closest("details")?.removeAttribute("open");
    document.querySelectorAll("details[data-menu]").forEach((m) => (m.open = false));
    el.scrollIntoView({ block: "nearest", behavior: "smooth" });
  };
  for (const b of document.querySelectorAll("[data-reveal]")) b.addEventListener("click", () => reveal(b.dataset.reveal));
  for (const b of document.querySelectorAll("[data-hide]")) b.addEventListener("click", () => { document.querySelector(b.dataset.hide).hidden = true; });

  // Lightbox for the images in the file viewer: arrow keys, Esc, swipe, download.
  const lb = document.querySelector(".lightbox");
  const lbItems = [...document.querySelectorAll("[data-lightbox]")];
  if (lb && lbItems.length) {
    const img = lb.querySelector("img"), name = lb.querySelector(".lb-name"), count = lb.querySelector(".lb-count"), dl = lb.querySelector(".lb-dl");
    let i = 0;
    const show = (n) => {
      i = (n + lbItems.length) % lbItems.length;
      const it = lbItems[i];
      img.src = it.getAttribute("href"); img.alt = it.dataset.name;
      name.textContent = it.dataset.name; count.textContent = `${i + 1} / ${lbItems.length}`; dl.href = it.dataset.download;
      for (const d of [-1, 1]) { const pre = new Image(); pre.src = lbItems[(i + d + lbItems.length) % lbItems.length].getAttribute("href"); }
    };
    const open = (n) => { lb.classList.toggle("solo", lbItems.length === 1); lb.hidden = false; document.body.style.overflow = "hidden"; show(n); lb.querySelector(".lb-close").focus(); };
    const close = () => { lb.hidden = true; document.body.style.overflow = ""; lbItems[i]?.focus(); };
    lbItems.forEach((it, n) => it.addEventListener("click", (e) => { e.preventDefault(); open(n); }));
    lb.addEventListener("click", (e) => {
      const act = e.target.closest("[data-lb]")?.dataset.lb;
      if (act === "close") close(); else if (act === "prev") show(i - 1); else if (act === "next") show(i + 1);
      else if (e.target === lb) close();
    });
    document.addEventListener("keydown", (e) => {
      if (lb.hidden) return;
      if (e.key === "Escape") close(); else if (e.key === "ArrowLeft") show(i - 1); else if (e.key === "ArrowRight") show(i + 1);
    });
    let x0 = null;
    lb.addEventListener("touchstart", (e) => (x0 = e.touches[0].clientX), { passive: true });
    lb.addEventListener("touchend", (e) => { if (x0 === null) return; const dx = e.changedTouches[0].clientX - x0; if (Math.abs(dx) > 50) show(i + (dx < 0 ? 1 : -1)); x0 = null; });
  }

  // Rename: the pencil after the title changes the heading to a form.
  const renameForm = document.querySelector("[data-rename-form]");
  if (renameForm) {
    const title = document.querySelector("[data-title]");
    const input = renameForm.querySelector("input[name=title]");
    const toggle = (edit) => {
      title.hidden = edit;
      renameForm.hidden = !edit;
      if (edit) { input.focus(); input.select(); } else { input.value = input.defaultValue; }
    };
    document.querySelector("[data-rename]").addEventListener("click", () => toggle(true));
    renameForm.querySelector("[data-rename-cancel]").addEventListener("click", () => toggle(false));
    input.addEventListener("keydown", (e) => { if (e.key === "Escape") toggle(false); });
  }

  // Upload.
  const uploaders = [...document.querySelectorAll("form.uploader")];
  uploaders.forEach(setupUploader);

  // A drop anywhere on the page and a paste (Ctrl+V) go to the first uploader.
  const main = uploaders[0];
  if (main) {
    let depth = 0;
    const hasFiles = (e) => [...(e.dataTransfer?.types ?? [])].includes("Files");
    document.addEventListener("dragenter", (e) => { if (hasFiles(e)) { depth++; main.classList.add("dragging"); } });
    document.addEventListener("dragleave", () => { if (--depth <= 0) { depth = 0; main.classList.remove("dragging"); } });
    document.addEventListener("dragover", (e) => { if (hasFiles(e)) e.preventDefault(); });
    document.addEventListener("drop", async (e) => {
      if (!hasFiles(e)) return;
      e.preventDefault();
      depth = 0;
      main.classList.remove("dragging");
      main.drop.setFiles(await filesFromDrop(e.dataTransfer));
    });
    document.addEventListener("paste", (e) => {
      if (e.target.closest?.("input, textarea")) return;
      const files = [...(e.clipboardData?.files ?? [])];
      if (files.length) main.drop.setFiles(files.map((file) => ({ file, path: file.name || "vlozeno.png" })));
    });
  }

  function setupUploader(form) {
    const zone = form.querySelector(".dropzone");
    const staged = form.querySelector(".staged");
    const pickFiles = form.querySelector("input[data-pick=files]");
    const pickFolder = form.querySelector("input[data-pick=folder]");
    const unpack = form.querySelector(".unpack");
    const submit = form.querySelector("button[type=submit]");
    const submitLabel = form.querySelector(".submit-label");
    const bar = form.querySelector(".bar");
    const error = form.querySelector(".error");
    const defaultLabel = submitLabel.textContent;
    let files = []; // { file, path }

    const setFiles = (list) => {
      const hidden = form.closest("[data-revealable]");
      if (hidden && list.length) hidden.hidden = false;
      files = list;
      error.hidden = true;
      render();
      if (files.length) staged.scrollIntoView({ block: "nearest", behavior: "smooth" });
    };
    form.drop = { setFiles };

    zone.addEventListener("click", (e) => { if (!e.target.closest("[data-open]")) pickFiles.click(); });
    zone.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); pickFiles.click(); } });
    form.querySelector("[data-open=folder]").addEventListener("click", (e) => { e.stopPropagation(); pickFolder.click(); });
    for (const input of [pickFiles, pickFolder]) {
      input.addEventListener("change", () => {
        setFiles([...input.files].map((file) => ({ file, path: file.webkitRelativePath || file.name })));
        input.value = "";
      });
    }
    form.querySelector(".clear").addEventListener("click", () => setFiles([]));

    // A drop directly on an uploader (for example "replace the content" on the detail page).
    if (form !== uploaders[0]) {
      zone.addEventListener("dragover", (e) => { e.preventDefault(); e.stopPropagation(); zone.classList.add("over"); });
      zone.addEventListener("dragleave", () => zone.classList.remove("over"));
      zone.addEventListener("drop", async (e) => {
        e.preventDefault(); e.stopPropagation(); zone.classList.remove("over");
        setFiles(await filesFromDrop(e.dataTransfer));
      });
    }

    function render() {
      form.classList.toggle("has-files", files.length > 0);
      staged.hidden = files.length === 0;
      if (!files.length) return;
      const d = describe(files);
      form.querySelector(".staged-ic").innerHTML = icon(d.icon);
      form.querySelector(".staged-title").textContent = d.title;
      form.querySelector(".staged-sub").textContent = d.sub;
      const ul = form.querySelector(".staged-files ul");
      ul.replaceChildren(...files.slice(0, 300).map((f) => Object.assign(document.createElement("li"), { textContent: `${f.path} (${size(f.file.size)})` })));
      form.querySelector(".staged-files").hidden = files.length < 2;
      unpack.hidden = !d.archive;
      const title = form.querySelector("input[name=title]");
      if (title) title.placeholder = d.suggestedTitle ? t("Automatic: {0}", d.suggestedTitle) : t("Automatic");
    }

    form.addEventListener("submit", (e) => {
      e.preventDefault();
      if (!files.length) { pickFiles.click(); return; }
      const fd = new FormData();
      for (const el of form.querySelectorAll("input[name], select[name]")) {
        if (el.type === "file") continue;
        if (el.type === "checkbox" || el.type === "radio") { if (el.checked && !el.closest("[hidden]")) fd.append(el.name, el.value); continue; }
        if (el.value) fd.append(el.name, el.value);
      }
      for (const f of files) fd.append("files", f.file, f.path);

      const xhr = new XMLHttpRequest();
      xhr.open(form.dataset.method, form.dataset.endpoint);
      xhr.setRequestHeader("X-Drop-CSRF", csrf);
      xhr.setRequestHeader("Accept", "application/json");
      xhr.upload.onprogress = (ev) => {
        if (!ev.lengthComputable) return;
        const pct = Math.round((ev.loaded / ev.total) * 100);
        bar.firstElementChild.style.width = pct + "%";
        submitLabel.textContent = pct < 100 ? t("Uploading… {0} %", pct) : t("Processing…");
      };
      xhr.onload = () => {
        let body = {};
        try { body = JSON.parse(xhr.responseText); } catch {}
        if (xhr.status >= 200 && xhr.status < 300) {
          location.href = form.dataset.mode === "new" ? `/a/${body.id}?new=1` : `${location.pathname}?updated=1`;
        } else {
          fail(body.error || t("The upload failed (HTTP {0}).", xhr.status));
        }
      };
      xhr.onerror = () => fail(t("The connection to the server failed."));
      error.hidden = true;
      bar.hidden = false;
      bar.firstElementChild.style.width = "0";
      submit.disabled = true;
      xhr.send(fd);
    });

    function fail(msg) {
      error.textContent = msg;
      error.hidden = false;
      bar.hidden = true;
      submit.disabled = false;
      submitLabel.textContent = defaultLabel;
    }
  }

  // What the selection becomes (the same rules as on the server, only for the preview).
  function describe(files) {
    const total = files.reduce((s, f) => s + f.file.size, 0);
    let paths = files.map((f) => f.path.replace(/^\/+/, ""));
    let root = null;
    if (paths.length && paths.every((p) => p.includes("/"))) {
      const first = paths[0].split("/")[0];
      if (paths.every((p) => p.startsWith(first + "/"))) { root = first; paths = paths.map((p) => p.slice(first.length + 1)); }
    }
    const one = files.length === 1;
    const name = files[0].path.split("/").pop();
    if (one && /\.(zip|tar\.gz|tgz|tar)$/i.test(name)) {
      return { icon: "files", title: name, sub: `${t("Archive")} · ${size(total)}`, archive: true, suggestedTitle: name };
    }
    const index = paths.find((p) => /^index\.html?$/i.test(p));
    if (index || (one && /\.html?$/i.test(name))) {
      return { icon: "web", title: t("Site"), sub: `${count(files.length)} · ${size(total)} · ${t("opens {0}", index ?? name)}`, suggestedTitle: root ?? (one ? name : t("the page title")) };
    }
    if (one) return { icon: "file", title: name, sub: `${t("File to download")} · ${size(total)}`, suggestedTitle: name };
    return { icon: "files", title: root ?? count(files.length), sub: `${t("{0} to download", count(files.length))} · ${size(total)}`, suggestedTitle: root };
  }

  async function filesFromDrop(dt) {
    const entries = [...dt.items].map((i) => i.webkitGetAsEntry?.()).filter(Boolean);
    if (!entries.length) return [...dt.files].map((file) => ({ file, path: file.name }));
    const out = [];
    for (const entry of entries) await walk(entry, "", out);
    return out;
  }

  async function walk(entry, prefix, out) {
    if (entry.isFile) {
      const file = await new Promise((res, rej) => entry.file(res, rej));
      out.push({ file, path: prefix + entry.name });
    } else if (entry.isDirectory) {
      const reader = entry.createReader();
      let batch;
      do {
        batch = await new Promise((res, rej) => reader.readEntries(res, rej));
        for (const child of batch) await walk(child, prefix + entry.name + "/", out);
      } while (batch.length);
    }
  }

  function count(n) { return plural(n, "{0} file", "{0} files"); }

  function size(b) {
    const u = ["B", "kB", "MB", "GB"]; let i = 0;
    while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; }
    return (i ? b.toFixed(b < 10 ? 1 : 0).replace(".", lang === "cs" ? "," : ".") : b) + " " + u[i];
  }

  function icon(name) {
    const p = {
      web: "<rect x='3' y='4' width='18' height='16' rx='2'/><path d='M3 9h18'/>",
      file: "<path d='M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z'/><path d='M14 3v5h5'/>",
      files: "<path d='M15 7H8a2 2 0 0 0-2 2v11a2 2 0 0 0 2 2h8a2 2 0 0 0 2-2V10z'/><path d='M15 7v3h3'/><path d='M9 4h6l2 2'/>",
    }[name];
    return `<svg width="26" height="26" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${p}</svg>`;
  }
})();

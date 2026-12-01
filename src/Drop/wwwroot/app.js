// drop — drobnosti pro webové rozhraní (bez frameworku; CSP povoluje jen tento soubor).
(() => {
  "use strict";
  const csrf = document.querySelector('meta[name="drop-csrf"]')?.content ?? "";

  // Časy: ISO → místní čas uživatele.
  const fmt = new Intl.DateTimeFormat("cs-CZ", { dateStyle: "medium", timeStyle: "short" });
  for (const t of document.querySelectorAll("time[datetime]")) {
    const d = new Date(t.getAttribute("datetime"));
    if (!isNaN(d)) { t.textContent = fmt.format(d); t.title = d.toISOString(); }
  }

  // Kopírování odkazů.
  for (const b of document.querySelectorAll("[data-copy]")) {
    b.addEventListener("click", async () => {
      const input = document.querySelector(b.dataset.copy);
      try { await navigator.clipboard.writeText(input.value); } catch { input.select(); document.execCommand("copy"); }
      const orig = b.textContent; b.textContent = "Zkopírováno"; setTimeout(() => (b.textContent = orig), 1500);
    });
  }

  // Potvrzení nebezpečných akcí.
  for (const f of document.querySelectorAll("form[data-confirm]")) {
    f.addEventListener("submit", (e) => { if (!confirm(f.dataset.confirm)) e.preventDefault(); });
  }
  for (const c of document.querySelectorAll("[data-autosubmit]")) {
    c.addEventListener("change", () => c.form.submit());
  }

  // Nahrávání: soubory, složky (i přetažením) → multipart na API s CSRF hlavičkou.
  for (const form of document.querySelectorAll("form.uploader")) setupUploader(form);

  function setupUploader(form) {
    const zone = form.querySelector(".dropzone");
    const picked = form.querySelector(".picked");
    const summary = form.querySelector(".picked-summary");
    const list = form.querySelector(".picked-list");
    const submit = form.querySelector("button[type=submit]");
    const progress = form.querySelector("progress");
    const error = form.querySelector(".error");
    let files = []; // { file, path }

    const show = () => {
      picked.hidden = files.length === 0;
      submit.disabled = files.length === 0;
      const total = files.reduce((s, f) => s + f.file.size, 0);
      summary.textContent = `${files.length} ${files.length === 1 ? "soubor" : files.length < 5 ? "soubory" : "souborů"}, ${size(total)}`;
      list.replaceChildren(...files.slice(0, 200).map((f) => { const li = document.createElement("li"); li.textContent = f.path; return li; }));
      if (files.length > 200) { const li = document.createElement("li"); li.textContent = `… a dalších ${files.length - 200}`; list.append(li); }
    };

    for (const input of form.querySelectorAll("input[type=file]")) {
      input.addEventListener("change", () => {
        files = [...input.files].map((file) => ({ file, path: file.webkitRelativePath || file.name }));
        input.value = "";
        show();
      });
    }
    form.querySelector(".clear").addEventListener("click", () => { files = []; show(); });

    zone.addEventListener("dragover", (e) => { e.preventDefault(); zone.classList.add("over"); });
    zone.addEventListener("dragleave", () => zone.classList.remove("over"));
    zone.addEventListener("drop", async (e) => {
      e.preventDefault();
      zone.classList.remove("over");
      const entries = [...e.dataTransfer.items].map((i) => i.webkitGetAsEntry?.()).filter(Boolean);
      if (entries.length) {
        files = [];
        for (const entry of entries) await walk(entry, "", files);
      } else {
        files = [...e.dataTransfer.files].map((file) => ({ file, path: file.name }));
      }
      show();
    });

    form.addEventListener("submit", (e) => {
      e.preventDefault();
      if (!files.length) return;
      const fd = new FormData();
      for (const el of form.querySelectorAll("input[name], select[name]")) {
        if (el.type === "file") continue;
        if (el.type === "checkbox") { if (el.checked) fd.append(el.name, el.value); continue; }
        if (el.value) fd.append(el.name, el.value);
      }
      for (const f of files) fd.append("files", f.file, f.path);

      const xhr = new XMLHttpRequest();
      xhr.open(form.dataset.method, form.dataset.endpoint);
      xhr.setRequestHeader("X-Drop-CSRF", csrf);
      xhr.setRequestHeader("Accept", "application/json");
      xhr.upload.onprogress = (ev) => { if (ev.lengthComputable) progress.value = (ev.loaded / ev.total) * 100; };
      xhr.onload = () => {
        let body = {};
        try { body = JSON.parse(xhr.responseText); } catch {}
        if (xhr.status >= 200 && xhr.status < 300) {
          location.href = form.dataset.mode === "new" ? "/a/" + body.id : location.pathname;
        } else {
          fail(body.error || `Chyba ${xhr.status}`);
        }
      };
      xhr.onerror = () => fail("Spojení selhalo.");
      error.hidden = true;
      progress.hidden = false;
      progress.value = 0;
      submit.disabled = true;
      xhr.send(fd);
    });

    function fail(msg) { error.textContent = msg; error.hidden = false; progress.hidden = true; submit.disabled = false; }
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

  function size(b) {
    const u = ["B", "kB", "MB", "GB"]; let i = 0;
    while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; }
    return (i ? b.toFixed(b < 10 ? 1 : 0).replace(".", ",") : b) + " " + u[i];
  }
})();

// drop site data: a small key-value store (JSON values) for this site. All users of the site see
// the same data. Read: everybody who can open the site. Change: signed-in users with access, and
// everybody for a public site. Usage: <script src="/__drop/data.js"></script>, then window.drop.
(() => {
  "use strict";
  const base = location.origin + "/__drop/";
  const etags = new Map();

  async function call(method, path, body, headers = {}) {
    const init = { method, headers: { Accept: "application/json", ...headers }, credentials: "same-origin", cache: "no-store" };
    if (body !== undefined) {
      init.body = JSON.stringify(body);
      init.headers["Content-Type"] = "application/json";
    }
    const r = await fetch(base + path, init);
    if (!r.ok && r.status !== 404) {
      let message = r.statusText;
      try { message = (await r.json()).error || message; } catch { /* not JSON */ }
      const e = new Error(message);
      e.status = r.status;
      throw e;
    }
    return r;
  }

  const keyPath = (key) => "data/" + String(key).split("/").map(encodeURIComponent).join("/");

  const drop = {
    /** The value of the key, or the fallback if the key does not exist. */
    async get(key, fallback = null) {
      const r = await call("GET", keyPath(key));
      if (r.status === 404) { etags.delete(key); return fallback; }
      etags.set(key, r.headers.get("ETag"));
      return r.json();
    },

    /** Save a value (any JSON value). The last save wins; use update() for a safe change of shared data. */
    async set(key, value) {
      const r = await call("PUT", keyPath(key), value);
      etags.set(key, r.headers.get("ETag"));
      return value;
    },

    /**
     * Change a value with a function: fn(old) returns the new value. If another user changed the
     * value at the same time, read it again and call fn again.
     */
    async update(key, fn, fallback = null) {
      for (let attempt = 0; attempt < 5; attempt++) {
        const old = await drop.get(key, fallback);
        const tag = etags.get(key);
        const value = await fn(old);
        try {
          const r = await call("PUT", keyPath(key), value, tag ? { "If-Match": tag } : { "If-None-Match": "*" });
          etags.set(key, r.headers.get("ETag"));
          return value;
        } catch (e) {
          if (e.status !== 412) throw e;
        }
      }
      throw new Error("The value changes too frequently. Try again.");
    },

    /** Delete the key. */
    async remove(key) {
      await call("DELETE", keyPath(key));
      etags.delete(key);
    },

    /** All data: { rev, data: { key: value, … } }. */
    async all() {
      return (await call("GET", "data")).json();
    },

    /** The current user ({ name } or null) and if the user can change the data: { user, canWrite }. */
    async me() {
      return (await call("GET", "me")).json();
    },

    /**
     * Call callback(data, rev) now and after each change (also from other users). The check runs every
     * few seconds while the page is visible. Returns a function that stops the watch.
     */
    watch(callback, intervalMs = 3000) {
      let rev = -1, timer = null, stopped = false;
      const check = async () => {
        if (stopped) return;
        try {
          if (document.visibilityState !== "hidden") {
            const r = await (await call("GET", "data?since=" + rev)).json();
            if (r.data && r.rev !== rev) { rev = r.rev; callback(r.data, r.rev); }
          }
        } catch (e) {
          console.warn("drop.watch:", e.message);
        }
        if (!stopped) timer = setTimeout(check, intervalMs);
      };
      check();
      return () => { stopped = true; clearTimeout(timer); };
    },
  };

  window.drop = drop;
})();

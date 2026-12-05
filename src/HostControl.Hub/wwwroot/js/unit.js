// Unit page: logs (reload / follow) and the job banner.
(() => {
    "use strict";

    const log = document.getElementById("log");
    const tail = document.getElementById("log-tail");
    const follow = document.getElementById("log-follow");
    let followTimer = null;

    const reloadButton = document.getElementById("log-reload");
    const bar = document.getElementById("log-bar");
    const containerSelect = document.getElementById("log-container");
    const levelButtons = bar ? [...bar.querySelectorAll("button[data-level]")] : [];
    const shown = new Set(levelButtons.map(b => b.dataset.level));
    let lines = [];

    // Hides lines by level and container without rebuilding them.
    function applyFilter() {
        const container = containerSelect?.value ?? "";
        for (const l of lines) {
            const visible = shown.has(l.level) && (!container || l.container === container);
            l.el.classList.toggle("hide", !visible);
        }
    }

    function render(text) {
        const L = window.HostControlLog;
        if (!L) {
            // Without the classifier the raw text stays readable; say why the colours are missing.
            const why = (window.hcErrors ?? []).join(" · ") || "logview.js nicht geladen";
            log.textContent = `[Farbdarstellung nicht verfügbar: ${why} · ${navigator.userAgent}]\n` + text;
            return;
        }
        lines = L.parse(text);
        const counts = { error: 0, warn: 0, info: 0, access: 0, plain: 0 };
        const containers = new Set();
        const frag = document.createDocumentFragment();
        for (const l of lines) {
            counts[l.level]++;
            const el = document.createElement("span");
            el.className = "ln " + l.level + (l.status ? " s" + String(l.status)[0] : "");
            const tag = document.createElement("span");
            tag.className = "lv";
            tag.textContent = L.label(l);
            el.append(tag, " "); // the space keeps copied lines readable
            if (l.time) {
                const ts = document.createElement("span");
                ts.className = "ts";
                ts.textContent = L.formatTime(l.time) + " "; // the space keeps copied lines readable
                ts.title = l.time;
                el.append(ts);
            }
            if (l.container) {
                containers.add(l.container);
                const c = document.createElement("span");
                c.className = "ctr";
                c.textContent = l.container + " ";
                c.style.color = `hsl(${L.hueOf(l.container)} 65% 68%)`;
                el.append(c);
            }
            for (const [cls, text] of L.segments(l.msg, l.status)) {
                if (!cls) { el.append(text); continue; }
                const part = document.createElement("span");
                part.className = cls;
                part.textContent = text;
                el.append(part);
            }
            el.append("\n");
            l.el = el;
            frag.append(el);
        }
        log.replaceChildren(frag);
        for (const [level, n] of Object.entries(counts)) {
            const c = bar?.querySelector(`[data-count="${level}"]`);
            if (c) c.textContent = n;
        }
        if (containerSelect) {
            const current = containerSelect.value;
            const names = [...containers].sort();
            containerSelect.replaceChildren(new Option("Alle Container", ""), ...names.map(n => new Option(n, n)));
            containerSelect.value = names.includes(current) ? current : "";
            containerSelect.hidden = names.length < 2;
        }
        if (bar) bar.hidden = lines.length === 0;
        applyFilter();
    }

    for (const b of levelButtons) {
        b.addEventListener("click", () => {
            const on = b.getAttribute("aria-pressed") !== "true";
            b.setAttribute("aria-pressed", String(on));
            if (on) shown.add(b.dataset.level); else shown.delete(b.dataset.level);
            applyFilter();
        });
    }
    containerSelect?.addEventListener("change", applyFilter);

    async function loadLogs() {
        if (!log) return;
        if (reloadButton && !reloadButton.querySelector(".spinner")) {
            const s = document.createElement("span");
            s.className = "spinner";
            s.setAttribute("aria-hidden", "true");
            reloadButton.prepend(s);
            reloadButton.setAttribute("aria-busy", "true");
        }
        if (!log.dataset.loaded) log.textContent = "Lade Logs …";
        try {
            const r = await fetch(`${log.dataset.url}&tail=${tail?.value ?? 200}`, { credentials: "same-origin" });
            const text = await r.text();
            const atBottom = log.scrollTop + log.clientHeight >= log.scrollHeight - 24;
            if (!r.ok || !text || text.startsWith("[Fehler]")) {
                log.textContent = text || "(leer)";
                lines = [];
                if (bar) bar.hidden = true;
            } else render(text);
            if (atBottom || !log.dataset.loaded) log.scrollTop = log.scrollHeight;
            log.dataset.loaded = "1";
        } catch (e) {
            log.textContent = "Logs konnten nicht geladen werden: " + e;
        } finally {
            reloadButton?.querySelector(".spinner")?.remove();
            reloadButton?.removeAttribute("aria-busy");
        }
    }

    if (log) {
        loadLogs();
        reloadButton?.addEventListener("click", loadLogs);
        tail?.addEventListener("change", loadLogs);
        follow?.addEventListener("change", () => {
            clearInterval(followTimer);
            if (follow.checked) followTimer = setInterval(loadLogs, 5000);
        });
    }

    const job = document.getElementById("job");
    if (!job) return;
    const title = document.getElementById("job-title");
    const line = document.getElementById("job-line");
    const output = document.getElementById("job-output");
    const jobLog = document.getElementById("job-log");
    const toggle = document.getElementById("job-toggle");
    const names = {
        start: "Starten", stop: "Stoppen", restart: "Neu starten",
    };
    const describe = (action) => {
        const m = /^backup-(save|restore) (\d)$/.exec(action ?? "");
        if (m) return m[1] === "save" ? `Backup in Platz ${m[2]} speichern` : `Backup ${m[2]} wiederherstellen`;
        return names[action] ?? action ?? "Auftrag";
    };

    toggle?.addEventListener("click", () => {
        const open = output.hidden;
        output.hidden = !open;
        toggle.setAttribute("aria-expanded", String(open));
    });

    async function poll() {
        try {
            const r = await fetch(job.dataset.jobUrl, { credentials: "same-origin" });
            const data = await r.json();
            if (!r.ok) {
                job.classList.add("bad");
                title.textContent = data.error ?? "Auftrag nicht gefunden";
                return;
            }
            const lines = (data.output ?? "").trim().split("\n");
            line.textContent = lines[lines.length - 1] ?? "";
            jobLog.textContent = data.output || "…";
            jobLog.scrollTop = jobLog.scrollHeight;
            if (data.state === "running") {
                title.textContent = describe(data.action) + " …";
                setTimeout(poll, 2000);
                return;
            }
            const ok = data.state === "succeeded";
            job.classList.add(ok ? "ok" : "bad");
            const icon = document.getElementById("job-icon");
            if (icon) icon.innerHTML = ok
                ? '<svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12.5l4.5 4.5L19 7"/></svg>'
                : '<svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round"><path d="M6 6l12 12M18 6L6 18"/></svg>';
            title.textContent = describe(data.action) + (ok ? " – fertig" : ` – fehlgeschlagen (Exit ${data.exitCode})`);
            if (!ok && output.hidden) toggle.click();
            loadLogs();
            const reload = document.createElement("a");
            reload.href = location.pathname;
            reload.className = "btn sm";
            reload.textContent = "Aktualisieren";
            toggle.before(reload);
        } catch {
            setTimeout(poll, 4000);
        }
    }
    poll();
})();

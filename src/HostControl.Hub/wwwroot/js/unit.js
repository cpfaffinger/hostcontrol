// Unit page: logs (reload / follow) and the job banner.
(() => {
    "use strict";

    const log = document.getElementById("log");
    const tail = document.getElementById("log-tail");
    const follow = document.getElementById("log-follow");
    const note = document.getElementById("log-note");
    const FOLLOW_MS = 5000;
    let followTimer = null;
    let request = null; // the log request under way: { abort: AbortController, byFollow }
    let loaded = false; // a log is shown (not an error)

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

    // A failed load does not throw away the log that is there: the reason goes beside it.
    function logFailed(why) {
        if (loaded && note) { note.textContent = `Aktualisieren fehlgeschlagen, gezeigt wird der vorige Stand: ${why}`; note.hidden = false; }
        else log.textContent = why;
    }

    // The next poll is planned after the last one has ended: every request runs "docker logs" on the host.
    function planFollow() {
        clearTimeout(followTimer);
        if (!follow?.checked) return;
        followTimer = setTimeout(() => { if (document.hidden) planFollow(); else loadLogs(true); }, FOLLOW_MS);
    }

    async function loadLogs(byFollow = false) {
        if (!log) return;
        // A new request replaces the one under way, whose answer could arrive later and overwrite the newer one.
        request?.abort.abort();
        clearTimeout(followTimer);
        const mine = request = { abort: new AbortController(), byFollow };
        if (reloadButton && !reloadButton.querySelector(".spinner")) {
            const s = document.createElement("span");
            s.className = "spinner";
            s.setAttribute("aria-hidden", "true");
            reloadButton.prepend(s);
            reloadButton.setAttribute("aria-busy", "true");
        }
        try {
            const r = await window.hcFetch(`${log.dataset.url}&tail=${tail?.value ?? 200}`, "text/plain", { signal: mine.abort.signal });
            const text = r.ok ? await r.text() : `[Fehler] HTTP ${r.status}`;
            if (mine !== request) return;
            if (text.startsWith("[Fehler]")) { logFailed(text); return; }
            const atBottom = log.scrollTop + log.clientHeight >= log.scrollHeight - 24;
            if (text) render(text);
            else {
                log.textContent = "(leer)";
                lines = [];
                if (bar) bar.hidden = true;
            }
            if (atBottom || !loaded) log.scrollTop = log.scrollHeight;
            loaded = true;
            if (note) note.hidden = true;
        } catch (e) {
            if (!mine.abort.signal.aborted) logFailed("Logs konnten nicht geladen werden: " + e.message);
        } finally {
            if (mine === request) {
                request = null;
                reloadButton?.querySelector(".spinner")?.remove();
                reloadButton?.removeAttribute("aria-busy");
                planFollow();
            }
        }
    }

    if (log) {
        log.textContent = "Lade Logs …";
        loadLogs();
        reloadButton?.addEventListener("click", () => loadLogs());
        tail?.addEventListener("change", () => loadLogs());
        follow?.addEventListener("change", () => {
            if (!follow.checked && request?.byFollow) request.abort.abort();
            if (!request) planFollow(); // otherwise planned when it has ended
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
        "image-update": "Image-Update", "compose-update": "Update", "compose-check": "Images prüfen",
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

    // The page was rendered while the job ran: state, buttons and backups are from before. It is loaded again once
    // ("done" in the address), but not under the hands of somebody who has started to fill in a form or to follow the
    // log, and not while a form is on its way: another address loaded then would abort the order.
    const query = new URLSearchParams(location.search);
    const reloaded = query.has("done");
    let touched = false;
    document.addEventListener("input", () => { touched = true; });
    document.addEventListener("submit", e => { if (!e.defaultPrevented) touched = true; });

    const icon = path => `<svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><path d="${path}"/></svg>`;
    const icons = { ok: "M5 12.5l4.5 4.5L19 7", bad: "M6 6l12 12M18 6L6 18", warn: "M12 5v9M12 19h.01", neutral: "M6 12h12" };

    function end(tone, text, detail) {
        job.classList.add("done", tone);
        const box = document.getElementById("job-icon");
        if (box) box.innerHTML = icon(icons[tone] ?? icons.neutral);
        title.textContent = text;
        if (detail) line.textContent = line.title = detail;
    }

    function showResult(data) {
        const ok = data.state === "succeeded";
        // An update has a result of its own; a partial one fails with exit code 1 like one that did nothing.
        const r = data.result ?? { tone: ok ? "ok" : "bad", text: ok ? "fertig" : `fehlgeschlagen${data.exitCode == null ? "" : ` (Exit ${data.exitCode})`}` };
        end(r.tone, `${describe(data.action)} – ${r.text}`, r.detail?.trim().split(/\n+/).join(" · "));
        if ((!ok || query.get("done") === "open") && output.hidden) toggle.click();
    }

    let result = null;
    let waits = 0;
    async function poll() {
        let data;
        try {
            const r = await window.hcFetch(job.dataset.jobUrl, "application/json");
            const gone = r.status === 404 || r.status === 400;
            if (gone && !result) {
                end("neutral", "Auftrag auf dem Agent nicht mehr vorhanden", "Der Agent merkt sich Aufträge 24 Stunden, und nur bis zu seinem nächsten Neustart.");
                return;
            }
            data = gone ? result : await r.json().catch(() => null);
            if (!gone && !r.ok || !data) throw new Error(data?.error ?? `HTTP ${r.status}`);
        } catch (e) {
            // The agent restarts, is busy or cannot be reached for a moment; the job goes on.
            if (!result) line.textContent = `Agent antwortet nicht, neuer Versuch … (${e.message})`;
            setTimeout(poll, 4000);
            return;
        }
        if (!result) {
            const lines = (data.output ?? "").trim().split("\n");
            line.textContent = lines[lines.length - 1] ?? "";
            jobLog.textContent = data.output || "…";
            jobLog.scrollTop = jobLog.scrollHeight;
            if (data.state === "running") {
                title.textContent = describe(data.action) + " …";
                setTimeout(poll, 2000);
                return;
            }
            result = data;
            showResult(data);
        }
        if (reloaded) return;
        // Before the hub has recorded an update, the page would show it as running again.
        if (!data.settled && ++waits < 15) { setTimeout(poll, 2000); return; }
        if (!touched) {
            query.set("done", output.hidden ? "1" : "open"); // output that is being read stays open
            location.replace(`${location.pathname}?${query}`);
            return;
        }
        loadLogs();
        const reload = document.createElement("a");
        reload.href = location.pathname;
        reload.className = "btn sm";
        reload.textContent = "Aktualisieren";
        toggle.before(reload);
    }
    poll();
})();

// Unit page: logs (reload / follow) and the job banner.
(() => {
    "use strict";

    const log = document.getElementById("log");
    const tail = document.getElementById("log-tail");
    const follow = document.getElementById("log-follow");
    let followTimer = null;

    const reloadButton = document.getElementById("log-reload");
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
            log.textContent = text || "(leer)";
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

// Unit page: logs (reload / follow) and job progress.
(() => {
    "use strict";

    const log = document.getElementById("log");
    const tail = document.getElementById("log-tail");
    const follow = document.getElementById("log-follow");
    let followTimer = null;

    async function loadLogs() {
        if (!log) return;
        try {
            const r = await fetch(`${log.dataset.url}&tail=${tail?.value ?? 200}`, { credentials: "same-origin" });
            const text = await r.text();
            const atBottom = log.scrollTop + log.clientHeight >= log.scrollHeight - 20;
            log.textContent = text || "(leer)";
            if (atBottom || !log.dataset.loaded) log.scrollTop = log.scrollHeight;
            log.dataset.loaded = "1";
        } catch (e) {
            log.textContent = "Logs konnten nicht geladen werden: " + e;
        }
    }

    if (log) {
        loadLogs();
        document.getElementById("log-reload")?.addEventListener("click", loadLogs);
        tail?.addEventListener("change", loadLogs);
        follow?.addEventListener("change", () => {
            clearInterval(followTimer);
            if (follow.checked) followTimer = setInterval(loadLogs, 5000);
        });
    }

    const job = document.getElementById("job");
    if (job) {
        const state = document.getElementById("job-state");
        const output = document.getElementById("job-output");
        const action = document.getElementById("job-action");
        const labels = { running: "läuft …", succeeded: "fertig", failed: "fehlgeschlagen" };
        const classes = { running: "warn", succeeded: "ok", failed: "bad" };

        async function poll() {
            try {
                const r = await fetch(job.dataset.jobUrl, { credentials: "same-origin" });
                const data = await r.json();
                if (!r.ok) {
                    state.textContent = data.error ?? "unbekannt";
                    state.className = "badge bad";
                    return;
                }
                action.textContent = data.action;
                state.textContent = labels[data.state] ?? data.state;
                state.className = "badge " + (classes[data.state] ?? "");
                output.textContent = data.output || "…";
                output.scrollTop = output.scrollHeight;
                if (data.state === "running") setTimeout(poll, 2000);
                else {
                    loadLogs();
                    const reload = document.createElement("a");
                    reload.href = location.pathname;
                    reload.textContent = " Seite aktualisieren";
                    state.after(reload);
                }
            } catch {
                setTimeout(poll, 4000);
            }
        }
        poll();
    }
})();

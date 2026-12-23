// Small page helpers: confirmations, copy buttons, overview filter, collapsible groups, onboarding status.

// Script errors of the page, so a page can show why a feature is missing (on a phone there is no console).
window.hcErrors = window.hcErrors || [];
window.addEventListener("error", e => {
    window.hcErrors.push(`${e.message} (${String(e.filename || "").split("/").pop().split("?")[0]}:${e.lineno}:${e.colno})`);
});

// Every background request of the page scripts. After the session has ended fetch follows the redirect to the login page
// and reports success: go there, instead of showing that page as a log or an old card as current. type: the content type
// a good answer has. Throws when there is no usable answer; error answers of the hub (r.ok false) are left to the caller.
window.hcFetch = async (url, type, options) => {
    const r = await fetch(url, { credentials: "same-origin", ...options });
    if (r.redirected && new URL(r.url).pathname.toLowerCase() === "/login") {
        location.assign("/Login?ReturnUrl=" + encodeURIComponent(location.pathname + location.search));
        throw new Error("Sitzung abgelaufen");
    }
    if (r.ok && !(r.headers.get("content-type") ?? "").startsWith(type)) throw new Error("unerwartete Antwort");
    return r;
};

(() => {
    "use strict";

    document.querySelectorAll("form.confirm-form").forEach(form => {
        form.addEventListener("submit", e => {
            if (!confirm(form.dataset.confirm || "Sicher?")) e.preventDefault();
        });
    });

    // Every submit shows a spinner in the pressed button until the next page arrives.
    const undoBusy = [];
    document.querySelectorAll("form").forEach(form => {
        form.addEventListener("submit", e => {
            if (e.defaultPrevented) return;
            const pressed = e.submitter ?? form.querySelector("button[type=submit]");
            setTimeout(() => {
                form.querySelectorAll("button[type=submit]").forEach(b => {
                    if (b.disabled) return;
                    b.disabled = true;
                    undoBusy.push(() => { b.disabled = false; });
                });
                if (pressed && !pressed.querySelector(".spinner")) {
                    pressed.setAttribute("aria-busy", "true");
                    const s = document.createElement("span");
                    s.className = "spinner";
                    s.setAttribute("aria-hidden", "true");
                    const icon = pressed.querySelector(":scope > svg");
                    if (icon) icon.replaceWith(s); else pressed.prepend(s);
                    undoBusy.push(() => {
                        pressed.removeAttribute("aria-busy");
                        if (icon) s.replaceWith(icon); else s.remove();
                    });
                }
            }, 0);
        });
    });
    // Pages restored from the back/forward cache must not keep busy buttons.
    window.addEventListener("pageshow", e => {
        if (!e.persisted) return;
        undoBusy.splice(0).forEach(undo => undo());
    });

    document.querySelectorAll("select[data-autosubmit]").forEach(select => {
        select.addEventListener("change", () => select.form?.requestSubmit());
    });

    document.querySelectorAll("[data-copy]").forEach(button => {
        button.addEventListener("click", async () => {
            const text = document.getElementById(button.dataset.copy)?.textContent ?? "";
            const label = button.querySelector("span") ?? button;
            try {
                await navigator.clipboard.writeText(text.trim());
                label.textContent = "Kopiert";
            } catch {
                label.textContent = "Bitte markieren";
            }
        });
    });

    document.querySelectorAll("[data-share]").forEach(button => {
        if (!navigator.share) { button.hidden = true; return; }
        button.addEventListener("click", () => {
            const text = document.getElementById(button.dataset.share)?.textContent ?? "";
            navigator.share({ title: "HostControl", text: text.trim() }).catch(() => {});
        });
    });

    // Collapsible groups (stages without containers); delegated, the overview replaces its cards.
    document.addEventListener("click", e => {
        const button = e.target.closest?.(".group-toggle");
        if (!button) return;
        const target = document.getElementById(button.getAttribute("aria-controls"));
        const open = button.getAttribute("aria-expanded") !== "true";
        button.setAttribute("aria-expanded", String(open));
        if (target) target.hidden = !open;
    });

    // Overview: server cards are collapsed by default and show a summary; the user's open cards are remembered
    // (localStorage). Search and scope open the cards with hits and collapse the others, without touching that memory.
    const STORE = "hc.openServers";
    const remembered = () => { try { return new Set(JSON.parse(localStorage.getItem(STORE) ?? "[]")); } catch { return new Set(); } };
    const remember = set => { try { localStorage.setItem(STORE, JSON.stringify([...set])); } catch { /* private mode */ } };
    const serverCards = () => [...document.querySelectorAll(".server-card[data-server]")];
    const setOpen = (card, open) => {
        card.classList.toggle("open", open);
        card.querySelector(".card-toggle")?.setAttribute("aria-expanded", String(open));
    };
    const toggleAll = document.getElementById("toggle-all");
    const syncToggleAll = () => {
        if (!toggleAll) return;
        const visible = serverCards().filter(c => !c.hidden);
        const allOpen = visible.length > 0 && visible.every(c => c.classList.contains("open"));
        toggleAll.dataset.open = allOpen ? "1" : "0";
    };

    const filter = document.getElementById("unit-filter");
    const scope = document.getElementById("unit-scope");
    let current = "all";
    const narrowed = () => (filter?.value ?? "").trim() !== "" || current !== "all";
    const apply = () => {
        const q = (filter?.value ?? "").trim().toLowerCase();
        const isNarrowed = narrowed();
        let visible = 0;
        document.querySelectorAll(".unit-row[data-search]").forEach(row => {
            const match = (!q || row.dataset.search.includes(q))
                && (current === "all" || (current === "problem" && row.dataset.problem === "1") || (current === "stopped" && row.dataset.stopped === "1"));
            row.hidden = !match;
            if (match) visible++;
        });
        // While filtering, open the collapsed groups so matches inside them show.
        document.querySelectorAll(".group-toggle").forEach(button => {
            const target = document.getElementById(button.getAttribute("aria-controls"));
            if (!target) return;
            if (isNarrowed) { target.hidden = false; button.hidden = true; }
            else { button.hidden = false; target.hidden = button.getAttribute("aria-expanded") !== "true"; }
        });
        const open = remembered();
        serverCards().forEach(card => {
            const rows = [...card.querySelectorAll(".unit-row")];
            const hits = rows.filter(r => !r.hidden).length;
            const chip = card.querySelector(".chip.hits");
            if (isNarrowed) {
                const named = (card.querySelector("h2")?.textContent ?? "").toLowerCase().includes(q);
                // A search for the server's own name opens it as well.
                const nameHit = q !== "" && named && current === "all";
                // A server that does not answer is a problem itself, whatever its units do.
                const down = current === "problem" && card.dataset.unreachable === "1" && (named || rows.some(r => r.dataset.search.includes(q)));
                if (down) visible++;
                setOpen(card, hits > 0 || nameHit);
                card.classList.toggle("no-hits", hits === 0 && !nameHit && !down);
                if (chip) { chip.hidden = down; chip.textContent = hits === 1 ? "1 Treffer" : `${hits} Treffer`; }
            } else {
                setOpen(card, open.has(card.dataset.server));
                card.classList.remove("no-hits");
                if (chip) chip.hidden = true;
            }
        });
        document.getElementById("no-match")?.classList.toggle("hidden", !isNarrowed || visible > 0);
        syncToggleAll();
    };

    // Open/close one card (delegated: the cards are replaced on refresh).
    document.addEventListener("click", e => {
        const button = e.target.closest?.(".card-toggle");
        const head = !button && e.target.closest?.(".server-card .server-head");
        // A click on the head's free space toggles as well; links and buttons in it keep their own job.
        if (!button && (!head || e.target.closest("a, button, input, select"))) return;
        const card = (button ?? head).closest(".server-card");
        const open = !card.classList.contains("open");
        setOpen(card, open);
        if (!narrowed()) {
            const set = remembered();
            if (open) set.add(card.dataset.server); else set.delete(card.dataset.server);
            remember(set);
        }
        syncToggleAll();
    });
    toggleAll?.addEventListener("click", () => {
        const open = toggleAll.dataset.open !== "1";
        const cards = serverCards().filter(c => !c.hidden);
        cards.forEach(c => setOpen(c, open));
        if (!narrowed()) remember(open ? new Set(cards.map(c => c.dataset.server)) : new Set());
        syncToggleAll();
    });

    filter?.addEventListener("input", apply);
    const initial = new URLSearchParams(location.search).get("q");
    if (filter && initial) filter.value = initial;
    scope?.querySelectorAll("button[data-scope]").forEach(button => {
        button.addEventListener("click", () => {
            current = button.dataset.scope;
            scope.querySelectorAll("button").forEach(b => b.setAttribute("aria-pressed", String(b === button)));
            apply();
        });
    });
    if (serverCards().length > 0) apply();

    // Overview: the page shows the hub's stored lists at once; each server card that is older is reloaded on its
    // own (a slow agent delays only its card), and while the page is open every card is refreshed periodically.
    const cardsBox = document.getElementById("server-cards");
    if (cardsBox) {
        const cards = () => [...cardsBox.querySelectorAll(".server-card[data-server]")];
        const set = (id, value) => { const el = document.getElementById(id); if (el) el.textContent = String(value); };
        // Same rules as Index.cshtml.cs, Count(), for the first view.
        const recount = () => {
            const rows = [...cardsBox.querySelectorAll(".unit-row")];
            const count = key => rows.filter(r => r.dataset[key] === "1").length;
            const problems = count("problem") + cards().filter(c => c.dataset.unreachable === "1").length;
            set("units-total", rows.length);
            set("count-all", rows.length);
            set("count-problem", problems);
            set("count-stopped", count("stopped"));
            set("kpi-running", count("running"));
            set("kpi-unknown", count("unknown"));
            const unknownPart = document.getElementById("kpi-unknown-part");
            if (unknownPart) unknownPart.hidden = count("unknown") === 0;
            set("kpi-dormant", count("dormant"));
            set("kpi-problems", problems);
            document.getElementById("kpi-problems")?.classList.toggle("bad", problems > 0);
            set("kpi-connected", cards().filter(c => c.dataset.connected === "1").length);
        };
        const reload = async card => {
            if (card.dataset.loading === "1") return;
            card.dataset.loading = "1";
            card.classList.add("refreshing");
            try {
                const r = await window.hcFetch(cardsBox.dataset.live + encodeURIComponent(card.dataset.server), "text/html");
                if (!r.ok) throw new Error(`HTTP ${r.status}`);
                const template = document.createElement("template");
                template.innerHTML = (await r.text()).trim();
                const fresh = template.content.querySelector(".server-card");
                if (!fresh) throw new Error("keine Server-Karte");
                // Keep a group the user opened open.
                const opened = card.querySelector(".group-toggle[aria-expanded=true]");
                if (opened) {
                    const toggle = fresh.querySelector(".group-toggle");
                    const target = toggle && fresh.querySelector("#" + CSS.escape(toggle.getAttribute("aria-controls")));
                    if (toggle && target) { toggle.setAttribute("aria-expanded", "true"); target.hidden = false; }
                }
                card.replaceWith(fresh);
                apply(); // open state and search hits for the new card
                recount();
            } catch {
                // Offline or the hub restarts: the next round tries again. Until then the card says that it is old.
                card.classList.add("reload-failed");
            } finally {
                card.classList.remove("refreshing");
                card.dataset.loading = "0";
            }
        };
        cards().filter(c => c.dataset.refresh === "1").forEach(reload);
        setInterval(() => {
            if (!document.hidden) cards().filter(c => c.dataset.enrolled === "1").forEach(reload);
        }, 30000);
    }

    // Add server: suggest the agent URL from the name.
    const name = document.getElementById("name");
    const agentUrl = document.getElementById("agentUrl");
    if (name && agentUrl && name.dataset.template) {
        let touched = agentUrl.value !== "";
        agentUrl.addEventListener("input", () => touched = true);
        name.addEventListener("input", () => {
            if (!touched) agentUrl.value = name.value ? name.dataset.template.replace("{name}", name.value.trim().toLowerCase()) : "";
        });
    }

    // Onboarding: wait for the agent, then reload.
    const waiting = document.querySelector("[data-enroll-status]");
    if (waiting) {
        const check = async () => {
            try {
                const r = await window.hcFetch(waiting.dataset.enrollStatus, "application/json");
                const data = await r.json();
                if (data.enrolled) { location.reload(); return; }
            } catch { /* retry */ }
            setTimeout(check, 3000);
        };
        setTimeout(check, 3000);
    }

    // Device code countdown.
    document.querySelectorAll("[data-expires]").forEach(el => {
        const end = Date.parse(el.dataset.expires);
        const tick = () => {
            const s = Math.max(0, Math.round((end - Date.now()) / 1000));
            el.textContent = s > 0 ? `läuft ab in ${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}` : "abgelaufen";
            if (s > 0) setTimeout(tick, 1000);
        };
        tick();
    });

    // API token form: a preset ticks the permissions it stands for; changing a tick yourself means "Eigene Auswahl".
    const scopeBoxes = document.querySelectorAll("input[name=scopes]");
    const customAccess = document.querySelector("input[name=access][value=custom]");
    if (scopeBoxes.length && customAccess) {
        const applyPreset = () => {
            const preset = document.querySelector("input[name=access]:checked")?.value;
            if (preset === "read") scopeBoxes.forEach(box => { box.checked = box.dataset.write !== "true"; });
            if (preset === "write") scopeBoxes.forEach(box => { box.checked = box.dataset.production !== "true"; });
        };
        document.querySelectorAll("input[name=access]").forEach(radio => radio.addEventListener("change", applyPreset));
        scopeBoxes.forEach(box => box.addEventListener("change", () => { customAccess.checked = true; }));
        applyPreset();
    }
})();

// Monitoring of a unit: the URL field is shown only for "URL" checks, automatic restart not for "off".
(() => {
    "use strict";
    for (const form of document.querySelectorAll("[data-monitor-form]")) {
        const mode = form.querySelector("[data-monitor-mode]");
        const url = form.querySelector("[data-monitor-url]");
        const restart = form.querySelector("[data-monitor-restart]");
        if (!mode) continue;
        const sync = () => {
            if (url) url.hidden = mode.value !== "url";
            if (restart) restart.hidden = mode.value === "off";
        };
        mode.addEventListener("change", () => { sync(); if (mode.value === "url") url?.querySelector("textarea")?.focus(); });
        sync();
    }
})();

// Small page helpers: confirmations, copy buttons, overview filter, agent URL suggestion.
(() => {
    "use strict";

    document.querySelectorAll("form.confirm-form").forEach(form => {
        form.addEventListener("submit", e => {
            if (!confirm(form.dataset.confirm || "Sicher?")) e.preventDefault();
        });
    });

    document.querySelectorAll("form").forEach(form => {
        form.addEventListener("submit", e => {
            if (e.defaultPrevented) return;
            setTimeout(() => form.querySelectorAll("button[type=submit]").forEach(b => b.disabled = true), 0);
        });
    });

    document.querySelectorAll("[data-copy]").forEach(button => {
        button.addEventListener("click", async () => {
            const text = document.getElementById(button.dataset.copy)?.textContent ?? "";
            try {
                await navigator.clipboard.writeText(text.trim());
                button.textContent = "Kopiert";
            } catch {
                button.textContent = "Bitte markieren und kopieren";
            }
        });
    });

    const filter = document.getElementById("unit-filter");
    const onlyProblems = document.getElementById("only-problems");
    const applyFilter = () => {
        const q = (filter?.value ?? "").trim().toLowerCase();
        const problems = onlyProblems?.checked;
        document.querySelectorAll("tr[data-search]").forEach(tr => {
            const match = (!q || tr.dataset.search.includes(q)) && (!problems || tr.dataset.problem === "1");
            tr.hidden = !match;
        });
    };
    filter?.addEventListener("input", applyFilter);
    onlyProblems?.addEventListener("change", applyFilter);

    const name = document.getElementById("name");
    const agentUrl = document.getElementById("agentUrl");
    if (name && agentUrl && name.dataset.template) {
        let touched = false;
        agentUrl.addEventListener("input", () => touched = true);
        name.addEventListener("input", () => {
            if (!touched) agentUrl.value = name.value ? name.dataset.template.replace("{name}", name.value.trim().toLowerCase()) : "";
        });
    }
})();

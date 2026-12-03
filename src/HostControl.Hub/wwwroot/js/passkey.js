// Passkey login and registration (WebAuthn JSON helpers of current browsers).
(() => {
    "use strict";
    const status = document.getElementById("passkey-status");
    const spinner = () => Object.assign(document.createElement("span"), { className: "spinner", ariaHidden: "true" });
    const say = (text, isError, busy) => {
        if (!status) return;
        status.replaceChildren(...(busy ? [spinner()] : []), document.createTextNode(text));
        status.classList.toggle("error", !!isError);
    };
    const busy = (button, on) => {
        button.disabled = on;
        button.toggleAttribute("aria-busy", on);
        if (on) button.prepend(spinner());
        else button.querySelector(":scope > .spinner")?.remove();
    };
    const token = () => document.querySelector('input[name="__RequestVerificationToken"]')?.value ?? "";

    async function post(url, body) {
        const response = await fetch(url, {
            method: "POST",
            credentials: "same-origin",
            headers: { "Content-Type": "application/json", "RequestVerificationToken": token() },
            body: JSON.stringify(body ?? {}),
        });
        const text = await response.text();
        let data = null;
        try { data = text ? JSON.parse(text) : null; } catch { /* not json */ }
        if (!response.ok) throw new Error(data?.error ?? `Fehler ${response.status}`);
        return data;
    }

    function supported() {
        if (window.PublicKeyCredential?.parseCreationOptionsFromJSON && window.PublicKeyCredential?.parseRequestOptionsFromJSON) return true;
        say("Dieser Browser unterstützt Passkeys nicht (aktuellen Chrome, Edge, Safari oder Firefox verwenden).", true);
        return false;
    }

    function explain(error) {
        if (error?.name === "NotAllowedError") return "Abgebrochen oder Zeit abgelaufen.";
        if (error?.name === "InvalidStateError") return "Dieser Passkey ist für das Konto schon registriert.";
        return error?.message ?? String(error);
    }

    const loginButton = document.getElementById("passkey-login");
    if (loginButton) {
        loginButton.addEventListener("click", async () => {
            if (!supported()) return;
            busy(loginButton, true);
            say("Warte auf Passkey …", false, true);
            try {
                const options = await post("/Login?handler=Options");
                const credential = await navigator.credentials.get({
                    publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options),
                });
                const returnUrl = loginButton.dataset.return || "/";
                const result = await post("/Login?handler=Verify&returnUrl=" + encodeURIComponent(returnUrl),
                    { credential: JSON.stringify(credential) });
                say("Angemeldet, einen Moment …", false, true);
                location.href = result?.redirect ?? "/";
            } catch (e) {
                say(explain(e), true);
                busy(loginButton, false);
            }
        });
    }

    const registerButton = document.getElementById("passkey-register");
    if (registerButton) {
        registerButton.addEventListener("click", async () => {
            if (!supported()) return;
            busy(registerButton, true);
            say("Warte auf Passkey …", false, true);
            try {
                const options = await post(registerButton.dataset.options);
                const credential = await navigator.credentials.create({
                    publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options),
                });
                const name = document.getElementById("passkey-name")?.value ?? "";
                const result = await post(registerButton.dataset.register, { credential: JSON.stringify(credential), name });
                say("Passkey gespeichert, einen Moment …", false, true);
                location.href = result?.redirect ?? "/";
            } catch (e) {
                say(explain(e), true);
                busy(registerButton, false);
            }
        });
    }
})();

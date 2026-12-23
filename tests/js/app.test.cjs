// The page scripts app.js and unit.js, with just enough DOM for them (dom.cjs). Run: node tests/js/app.test.cjs
"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const vm = require("node:vm");
const { open } = require("./dom.cjs");

class Element {
    constructor(tag) { this.tag = tag; this.children = []; this.attributes = {}; this.listeners = {}; this.disabled = false; this.className = ""; }
    setAttribute(name, value) { this.attributes[name] = String(value); }
    removeAttribute(name) { delete this.attributes[name]; }
    addEventListener(type, f) { (this.listeners[type] ??= []).push(f); }
    append(child) { child.parent = this; this.children.push(child); }
    prepend(child) { child.parent = this; this.children.unshift(child); }
    remove() { this.parent.children = this.parent.children.filter(c => c !== this); }
    replaceWith(other) { other.parent = this.parent; this.parent.children = this.parent.children.map(c => c === this ? other : c); }
    querySelector(selector) {
        if (selector === ".spinner") return this.children.find(c => c.className === "spinner") ?? null;
        if (selector === ":scope > svg") return this.children.find(c => c.tag === "svg") ?? null;
        return this.querySelectorAll(selector)[0] ?? null;
    }
    querySelectorAll(selector) { return selector === "button[type=submit]" ? this.children.filter(c => c.tag === "button") : []; }
}

function page(buttons) {
    const form = new Element("form");
    buttons.forEach(b => form.append(b));
    const listeners = {};
    const document = {
        createElement: tag => new Element(tag),
        getElementById: () => null,
        querySelector: () => null,
        querySelectorAll: s => s === "form" ? [form] : s === "button[aria-busy]" ? buttons.filter(b => "aria-busy" in b.attributes) : [],
        addEventListener: () => { },
    };
    const window = { addEventListener: (type, f) => (listeners[type] ??= []).push(f) };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, "../../src/HostControl.Hub/wwwroot/js/app.js"), "utf8"),
        { window, document, console, URLSearchParams, setTimeout: f => f(), setInterval: () => 0, navigator: {}, location: {}, localStorage: { getItem: () => null, setItem: () => { } }, sessionStorage: { getItem: () => null, setItem: () => { } } });
    return {
        submit: button => form.listeners.submit.forEach(f => f({ defaultPrevented: false, submitter: button })),
        back: () => listeners.pageshow.forEach(f => f({ persisted: true })),
    };
}

test("a page from the back/forward cache gets all its buttons and icons back", () => {
    const [check, update, locked] = [new Element("button"), new Element("button"), new Element("button")];
    const icon = new Element("svg");
    update.append(icon);
    locked.disabled = true; // disabled by the page itself
    const p = page([check, update, locked]);

    p.submit(update);
    assert.deepEqual([check.disabled, update.disabled], [true, true]);
    assert.ok(update.querySelector(".spinner"));

    p.back();
    assert.deepEqual([check.disabled, update.disabled, locked.disabled], [false, false, true]);
    assert.equal(update.querySelector(".spinner"), null);
    assert.equal(update.children[0], icon);
    assert.equal("aria-busy" in update.attributes, false);
});

// ---- overview ----

const row = (unit, flags = "", search = unit) => `<a class="unit-row" data-search="${search}" data-problem="${+flags.includes("p")}" data-stopped="${+flags.includes("s")}"
    data-running="${+flags.includes("r")}" data-dormant="${+flags.includes("d")}" data-unknown="${+flags.includes("u")}">${unit}</a>`;
const card = (id, rows, { unreachable = false, refresh = false } = {}) => `<section class="card server-card" data-server="${id}" data-enrolled="1" data-refresh="${+refresh}"
    data-connected="${+!unreachable}" data-unreachable="${+unreachable}"><div class="server-head"><button class="card-toggle" aria-expanded="false"></button><h2>${id}</h2><span class="chip hits" hidden></span></div>
    <div class="server-body">${rows.join("")}</div></section>`;
const overview = cards => `<input id="unit-filter" /><div id="unit-scope"><button data-scope="all"></button><button data-scope="problem"></button><button data-scope="stopped"></button></div>
    <span id="units-total">-</span><span id="count-all">-</span><span id="count-problem">-</span><span id="count-stopped">-</span><span id="kpi-connected">-</span><span id="kpi-running">-</span>
    <span id="kpi-unknown-part" hidden><span id="kpi-unknown">0</span></span><span id="kpi-dormant">-</span><span id="kpi-problems">-</span>
    <div id="server-cards" data-live="?handler=Server&amp;id=">${cards.join("")}</div><p class="hidden" id="no-match">-</p>`;

test("the overview counts a server that stopped answering, not the last known state of its units", async () => {
    const p = await open({
        scripts: ["app.js"], body: overview([card("web1", [row("shop", "r"), row("guacamole", "rp")]), card("host0", [row("wiki", "r"), row("old", "sd")], { refresh: true })]),
        answer: () => ({ body: card("host0", [row("wiki", "u"), row("old", "u")], { unreachable: true }) }),
    });
    const numbers = ["units-total", "count-all", "count-problem", "count-stopped", "kpi-connected", "kpi-running", "kpi-unknown", "kpi-dormant", "kpi-problems"].map(id => p.text("#" + id));
    assert.deepEqual(numbers, ["4", "4", "2", "0", "1", "2", "2", "0", "2"]);
    assert.equal(p.find("#kpi-unknown-part").hidden, false);
});

test("the filter for problems keeps the card of a server that does not answer", async () => {
    const p = await open({ scripts: ["app.js"], body: overview([card("web1", [row("shop", "r")]), card("host0", [row("wiki", "u")], { unreachable: true })]) });
    const dimmed = () => p.root.querySelectorAll(".server-card").filter(c => c.classList.contains("no-hits")).map(c => c.dataset.server);
    p.find("[data-scope=problem]").click();
    assert.deepEqual(dimmed(), ["web1"]);
    assert.equal(p.find("#no-match").classList.contains("hidden"), true);

    p.find("#unit-filter").value = "shop"; // nothing of host0 is asked for any more
    p.find("#unit-filter").fire("input");
    assert.deepEqual(dimmed(), ["web1", "host0"]);
    p.find("[data-scope=stopped]").click();
    p.find("#unit-filter").value = "";
    p.find("#unit-filter").fire("input");
    assert.deepEqual(dimmed(), ["web1", "host0"]);
});

test("a card that cannot be reloaded says so until it can", async () => {
    let reply = () => ({ status: 502, body: "<html>Bad gateway</html>" });
    const p = await open({ scripts: ["app.js"], body: overview([card("web1", [row("shop", "r")], { refresh: true })]), answer: () => reply() });
    const failed = () => p.find(".server-card").classList.contains("reload-failed");
    assert.equal(failed(), true);
    assert.equal(p.find(".server-card").classList.contains("refreshing"), false);
    reply = () => { throw new Error("offline"); };
    await p.pass(30000);
    assert.equal(failed(), true);
    reply = () => ({ body: card("web1", [row("shop", "r")]) });
    await p.pass(30000);
    assert.equal(failed(), false);
    assert.deepEqual(p.visits, []);
});

const login = { url: "/Login?ReturnUrl=%2F", body: "<html><h1>Anmelden</h1></html>" };

test("after the session has ended the pages go to the login instead of showing it as content", async () => {
    let p = await open({ scripts: ["app.js"], address: "/?q=shop", body: overview([card("web1", [], { refresh: true })]), answer: () => login });
    assert.deepEqual(p.visits, ["assign /Login?ReturnUrl=%2F%3Fq%3Dshop"]);
    p = await open({ scripts: ["app.js"], address: "/Servers/1", body: '<div data-enroll-status="?handler=EnrollStatus"></div>', answer: () => login });
    await p.pass(3000);
    assert.deepEqual(p.visits, ["assign /Login?ReturnUrl=%2FServers%2F1"]);
    p = await open({ scripts: ["app.js", "unit.js"], address: "/Units/1/compose/wiki", body: logs, answer: () => login });
    assert.deepEqual(p.visits, ["assign /Login?ReturnUrl=%2FUnits%2F1%2Fcompose%2Fwiki"]);
    assert.doesNotMatch(p.text("#log"), /Anmelden/);
});

// ---- unit page: logs ----

const logs = `<div><input type="checkbox" id="log-follow" /><select id="log-tail"><option value="200">200</option><option value="1000">1000</option></select><button id="log-reload"></button></div>
    <p id="log-note" hidden></p><pre id="log" data-url="?handler=Logs"></pre>`;
const plain = body => ({ type: "text/plain; charset=utf-8", body });
const later = () => { let done; const reply = new Promise(r => { done = r; }); return { reply, done }; };
const setFollow = (p, on) => { p.find("#log-follow").checked = on; p.find("#log-follow").fire("change"); };

test("following the log waits for the answer before it asks again, and not at all in a hidden tab", async () => {
    let slow = null;
    const p = await open({ scripts: ["app.js", "logview.js", "unit.js"], body: logs, answer: () => slow?.reply ?? plain("one\n") });
    assert.equal(p.requests.length, 1);
    setFollow(p, true);
    slow = later();
    await p.pass(5000);
    assert.equal(p.requests.length, 2);
    await p.pass(20000); // docker compose logs takes its time
    assert.equal(p.requests.length, 2);
    slow.done(plain("two\n"));
    slow = null;
    await p.flush();
    await p.pass(5000);
    assert.equal(p.requests.length, 3);
    p.hidden = true;
    await p.pass(60000);
    assert.equal(p.requests.length, 3);
    p.hidden = false;
    await p.pass(5000);
    assert.equal(p.requests.length, 4);

    slow = later();
    await p.pass(5000);
    setFollow(p, false);
    assert.equal(p.requests[4].signal.aborted, true);
    slow = null;
    await p.pass(60000);
    assert.equal(p.requests.length, 5);
    assert.equal(p.find("#log-reload").getAttribute("aria-busy"), null);
});

test("an older log answer does not replace a newer one", async () => {
    const first = later();
    const p = await open({ scripts: ["app.js", "logview.js", "unit.js"], body: logs, answer: url => url.endsWith("tail=200") ? first.reply : plain("a thousand lines\n") });
    p.find("#log-tail").value = "1000";
    p.find("#log-tail").fire("change");
    await p.flush();
    first.done(plain("two hundred lines\n"));
    await p.flush();
    assert.match(p.text("#log"), /a thousand lines/);
    assert.equal(p.find("#log-reload").getAttribute("aria-busy"), null);
});

test("a failed poll keeps the log and is noted beside it", async () => {
    let reply = () => plain("[Fehler] agent unreachable");
    const p = await open({ scripts: ["app.js", "logview.js", "unit.js"], body: logs, answer: () => reply() });
    assert.equal(p.text("#log"), "[Fehler] agent unreachable"); // nothing to keep yet
    assert.equal(p.find("#log-note").hidden, true);
    reply = () => plain("the log\n");
    setFollow(p, true);
    await p.pass(5000);
    assert.match(p.text("#log"), /the log/);

    for (const failure of [() => plain("[Fehler] agent unreachable"), () => ({ status: 502, body: "<html>Bad gateway</html>" }), () => { throw new Error("offline"); }]) {
        reply = failure;
        await p.pass(5000);
        assert.match(p.text("#log"), /the log/);
        assert.equal(p.find("#log-note").hidden, false);
        assert.doesNotMatch(p.text("#log-note"), /<html>/);
    }
    reply = () => plain("the log\n");
    await p.pass(5000);
    assert.equal(p.find("#log-note").hidden, true);
});

// ---- unit page: job banner ----

const banner = `<section class="job" id="job" data-job-url="?handler=Job&amp;id=42"><span id="job-icon"></span><div id="job-title">Auftrag läuft …</div><div id="job-line"></div>
    <button id="job-toggle" aria-expanded="false"></button><div id="job-output" hidden><pre id="job-log"></pre></div></section><form><textarea name="urls"></textarea></form>`;
const json = (body, status = 200) => ({ type: "application/json; charset=utf-8", status, body: JSON.stringify(body) });
const job = (state, more = {}) => json({ action: "restart", state, exitCode: state === "running" ? null : 0, output: "line one\nline two\n", result: null, settled: true, ...more });
const jobPage = (answer, address = "/Units/1/compose/wiki?job=42") => open({ scripts: ["app.js", "unit.js"], body: banner, address, answer });

test("a job survives a silent agent: the banner keeps asking and only a missing job ends it", async () => {
    let reply = () => json({ error: "agent unreachable" }, 503);
    const p = await jobPage(() => reply());
    const tones = () => ["ok", "bad", "warn", "neutral"].filter(t => p.find("#job").classList.contains(t));
    assert.match(p.text("#job-line"), /Agent antwortet nicht, neuer Versuch/);
    assert.deepEqual(tones(), []);
    reply = () => ({ status: 502, body: "<html>Bad gateway</html>" }); // Cloudflare's own page
    await p.pass(4000);
    reply = () => { throw new Error("offline"); };
    await p.pass(4000);
    assert.equal(p.requests.length, 3);
    assert.deepEqual(tones(), []);

    reply = () => job("running");
    await p.pass(4000);
    assert.equal(p.text("#job-title"), "Neu starten …");
    assert.equal(p.text("#job-line"), "line two");
    reply = () => json({ error: "not found" }, 404);
    await p.pass(2000);
    assert.equal(p.text("#job-title"), "Auftrag auf dem Agent nicht mehr vorhanden");
    const asked = p.requests.length;
    await p.pass(60000);
    assert.equal(p.requests.length, asked);
});

test("a finished job reloads the page once, when the hub has recorded it", async () => {
    let reply = () => job("running");
    const p = await jobPage(() => reply());
    reply = () => job("succeeded", { settled: false });
    await p.pass(2000);
    assert.equal(p.text("#job-title"), "Neu starten – fertig");
    assert.deepEqual(p.visits, []);
    reply = () => job("succeeded");
    await p.pass(2000);
    assert.deepEqual(p.visits, ["replace /Units/1/compose/wiki?job=42&done=1"]);

    const again = await jobPage(() => job("succeeded"), "/Units/1/compose/wiki?job=42&done=1");
    await again.pass(60000);
    assert.deepEqual(again.visits, []);
    assert.equal(again.requests.length, 1);
    assert.equal(again.text("#job-title"), "Neu starten – fertig");
});

test("the hub not recording a result does not keep the page waiting for ever", async () => {
    const p = await jobPage(() => job("succeeded", { settled: false }));
    await p.pass(120000);
    assert.equal(p.visits.length, 1);
});

test("a finished job does not throw away what is being typed", async () => {
    let reply = () => job("running");
    const p = await jobPage(() => reply());
    p.find("textarea").fire("input");
    reply = () => job("failed", { exitCode: 1 });
    await p.pass(2000);
    assert.deepEqual(p.visits, []);
    assert.equal(p.text("#job-title"), "Neu starten – fehlgeschlagen (Exit 1)");
    assert.equal(p.find("#job-output").hidden, false);
    assert.equal(p.find("#job a").textContent, "Aktualisieren");
});

test("a finished job does not reload the page while a form is on its way", async () => {
    // Loading another page now would abort the order that was just sent.
    let reply = () => job("running");
    const p = await jobPage(() => reply());
    p.find("form").fire("submit");
    reply = () => job("succeeded");
    await p.pass(2000);
    assert.deepEqual(p.visits, []);

    // A question answered with "Abbrechen" sends nothing.
    reply = () => job("running");
    const cancelled = await jobPage(() => reply());
    cancelled.find("form").addEventListener("submit", e => e.preventDefault());
    cancelled.find("form").fire("submit");
    reply = () => job("succeeded");
    await cancelled.pass(2000);
    assert.equal(cancelled.visits.length, 1);
});

test("the output somebody reads stays open when the page reloads itself", async () => {
    let reply = () => job("running");
    const p = await jobPage(() => reply());
    p.find("#job-toggle").click();
    reply = () => job("succeeded");
    await p.pass(2000);
    assert.deepEqual(p.visits, ["replace /Units/1/compose/wiki?job=42&done=open"]);

    const open = await jobPage(() => job("succeeded"), "/Units/1/compose/wiki?job=42&done=open");
    assert.equal(open.find("#job-output").hidden, false);
    assert.deepEqual(open.visits, []);
    const failed = await jobPage(() => job("failed", { exitCode: 1 }), "/Units/1/compose/wiki?job=42&done=open");
    assert.equal(failed.find("#job-output").hidden, false);
});

test("a result that is known stays when the agent forgets the job before the hub has recorded it", async () => {
    let reply = () => job("succeeded", { settled: false });
    const p = await jobPage(() => reply());
    reply = () => json({ error: "job not found" }, 404);
    await p.pass(60000);
    assert.equal(p.text("#job-title"), "Neu starten – fertig");
    assert.deepEqual(p.visits, ["replace /Units/1/compose/wiki?job=42&done=1"]);
});

test("the banner of an update names the result, not the exit code", async () => {
    const show = async (action, state, result) => {
        const p = await jobPage(() => job(state, { action, exitCode: 1, result }), "/Units/1/compose/wiki?job=42&done=1");
        return [p.text("#job-title"), p.text("#job-line"), ["ok", "bad", "warn", "neutral"].filter(t => p.find("#job").classList.contains(t)).join()];
    };
    assert.deepEqual(await show("compose-update", "failed", { tone: "warn", text: "teilweise", detail: "app: wiki:3 3.0 → 3.1\npull: db: timeout" }),
        ["Update – teilweise", "app: wiki:3 3.0 → 3.1 · pull: db: timeout", "warn"]);
    assert.deepEqual(await show("image-update", "succeeded", { tone: "neutral", text: "war aktuell", detail: null }), ["Image-Update – war aktuell", "line two", "neutral"]);
    assert.deepEqual(await show("compose-check", "succeeded", { tone: "warn", text: "neues Image bereit", detail: null }), ["Images prüfen – neues Image bereit", "line two", "warn"]);
});

// Just enough of a browser to run the page scripts in node without packages: elements with the few properties and
// selectors the scripts use, a clock the test moves, and requests the test answers. Used by app.test.cjs.
"use strict";
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const VOID = new Set(["input", "br", "img", "meta", "link", "hr"]);
const decode = s => s.replace(/&(amp|lt|gt|quot|#39);/g, (_, e) => ({ amp: "&", lt: "<", gt: ">", quot: '"', "#39": "'" })[e]);
const dashed = name => name.replace(/[A-Z]/g, c => "-" + c.toLowerCase());

class Element {
    constructor(tag) {
        this.tag = tag; this.attributes = {}; this.nodes = []; this.parent = null; this.listeners = {}; this.style = {};
        this.scrollTop = 0; this.scrollHeight = 0; this.clientHeight = 0;
        this.dataset = new Proxy({}, {
            get: (_, key) => this.attributes["data-" + dashed(key)],
            set: (_, key, value) => { this.attributes["data-" + dashed(key)] = String(value); return true; },
            has: (_, key) => "data-" + dashed(key) in this.attributes,
        });
        const names = () => new Set((this.attributes.class ?? "").split(/\s+/).filter(Boolean));
        const write = set => { this.attributes.class = [...set].join(" "); };
        this.classList = {
            contains: n => names().has(n),
            add: (...n) => write(new Set([...names(), ...n])),
            remove: (...n) => write(new Set([...names()].filter(x => !n.includes(x)))),
            toggle: (n, on) => { on ??= !names().has(n); if (on) this.classList.add(n); else this.classList.remove(n); return on; },
        };
        if (tag === "template") this.content = new Element("#fragment");
    }
    get id() { return this.attributes.id ?? ""; }
    get className() { return this.attributes.class ?? ""; }
    set className(v) { this.attributes.class = v; }
    get hidden() { return "hidden" in this.attributes; }
    set hidden(v) { if (v) this.attributes.hidden = ""; else delete this.attributes.hidden; }
    get checked() { return this._checked ?? "checked" in this.attributes; }
    set checked(v) { this._checked = v; }
    get disabled() { return "disabled" in this.attributes; }
    set disabled(v) { if (v) this.attributes.disabled = ""; else delete this.attributes.disabled; }
    get value() { return this._value ?? this.attributes.value ?? (this.tag === "select" ? this.children[0]?.value ?? "" : ""); }
    set value(v) { this._value = v; }
    get children() { return this.nodes.filter(n => n instanceof Element); }
    get textContent() { return this.nodes.map(n => n instanceof Element ? n.textContent : n).join(""); }
    set textContent(v) { this.replaceChildren(String(v)); }
    set innerHTML(html) { (this.content ?? this).replaceChildren(...parse(html)); }
    getAttribute(name) { return this.attributes[name] ?? null; }
    setAttribute(name, value) { this.attributes[name] = String(value); }
    removeAttribute(name) { delete this.attributes[name]; }

    insert(at, items) {
        for (const item of items.flatMap(n => n instanceof Element && n.tag === "#fragment" ? n.nodes.splice(0) : [n])) {
            if (item instanceof Element) { if (item.parent) item.remove(); item.parent = this; }
            this.nodes.splice(at++, 0, item instanceof Element ? item : String(item));
        }
    }
    append(...items) { this.insert(this.nodes.length, items); }
    prepend(...items) { this.insert(0, items); }
    before(...items) { this.parent.insert(this.parent.nodes.indexOf(this), items); }
    remove() { this.parent?.nodes.splice(this.parent.nodes.indexOf(this), 1); this.parent = null; }
    replaceWith(...items) { this.before(...items); this.remove(); }
    replaceChildren(...items) { for (const n of this.nodes) if (n instanceof Element) n.parent = null; this.nodes = []; this.append(...items); }

    matches(selector) { return selector.split(",").some(s => chain(this, s.trim().split(/\s+/))); }
    closest(selector) { for (let e = this; e; e = e.parent) if (e.matches(selector)) return e; return null; }
    querySelectorAll(selector) { return this.children.flatMap(c => [...(c.matches(selector) ? [c] : []), ...c.querySelectorAll(selector)]); }
    querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }

    addEventListener(type, f) { (this.listeners[type] ??= []).push(f); }
    fire(type) {
        const e = { type, target: this, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
        for (let n = this; n; n = n.parent) for (const f of n.listeners[type] ?? []) f(e);
    }
    click() { this.fire("click"); }
    focus() { }
}

function chain(element, parts) {
    const last = parts.at(-1), rest = parts.slice(0, -1);
    if (!single(element, last)) return false;
    if (rest.length === 0) return true;
    for (let p = element.parent; p; p = p.parent) if (chain(p, rest)) return true;
    return false;
}

function single(element, part) {
    const m = /^([\w-]*)((?:[#.][\w-]+|\[[^\]]+\])*)$/.exec(part);
    if (!m) throw new Error("dom.cjs does not know the selector " + part);
    if (m[1] && m[1] !== element.tag) return false;
    return (m[2].match(/[#.][\w-]+|\[[^\]]+\]/g) ?? []).every(t => {
        if (t[0] === "#") return element.id === t.slice(1);
        if (t[0] === ".") return element.classList.contains(t.slice(1));
        const [, name, value] = /^\[([\w-]+)(?:="?([^"\]]*)"?)?\]$/.exec(t);
        return name in element.attributes && (value === undefined || element.attributes[name] === value);
    });
}

function parse(html) {
    const root = new Element("#fragment");
    let at = root;
    for (const [token, close, tag, attributes, self] of html.matchAll(/<(\/?)([a-zA-Z][\w-]*)((?:\s+[\w:-]+(?:="[^"]*")?)*)\s*(\/?)>|[^<]+/g)) {
        if (!tag) { at.append(decode(token)); continue; }
        if (close) { at = at.parent; continue; }
        const e = new Element(tag.toLowerCase());
        for (const [, name, value] of attributes.matchAll(/([\w:-]+)(?:="([^"]*)")?/g)) e.attributes[name] = decode(value ?? "");
        at.append(e);
        if (!self && !VOID.has(e.tag)) at = e;
    }
    return root.nodes.splice(0);
}

const flush = async () => { for (let i = 0; i < 5; i++) await new Promise(setImmediate); };

/**
 * A page with the given body, running the named scripts of wwwroot/js. answer(url, request) gives the reply to a
 * request: { status, type, body, url } or a promise of it; throwing means the network failed.
 */
async function open({ body, address = "/", scripts, answer }) {
    const root = new Element("html");
    root.append(...parse(body));
    const where = new URL(address, "https://hub.example.com");
    const page = { root, requests: [], visits: [], now: 0, hidden: false, storage: {} };
    let timers = [], id = 0;
    const location = {
        href: where.href, pathname: where.pathname, search: where.search, hash: where.hash,
        assign: to => page.visits.push("assign " + to), replace: to => page.visits.push("replace " + to), reload: () => page.visits.push("reload"),
    };
    const document = {
        get hidden() { return page.hidden; },
        getElementById: i => root.querySelector("#" + i),
        querySelector: s => root.querySelector(s),
        querySelectorAll: s => root.querySelectorAll(s),
        createElement: t => new Element(t),
        createDocumentFragment: () => new Element("#fragment"),
        addEventListener: (type, f) => root.addEventListener(type, f),
    };
    const window = { addEventListener: () => { }, document, location };
    const storage = { getItem: k => page.storage[k] ?? null, setItem: (k, v) => { page.storage[k] = String(v); } };
    const fetch = async (url, options = {}) => {
        const request = { url, signal: options.signal, at: page.now };
        page.requests.push(request);
        const aborted = new Promise((_, reject) => options.signal?.addEventListener("abort", () => reject(new Error("aborted"))));
        aborted.catch(() => { });
        const r = await Promise.race([Promise.resolve().then(() => answer(url, request)), aborted]);
        const status = r.status ?? 200;
        return {
            status, ok: status >= 200 && status < 300, redirected: r.url !== undefined, url: new URL(r.url ?? url, where).href,
            headers: { get: () => r.type ?? "text/html; charset=utf-8" }, text: async () => r.body ?? "", json: async () => JSON.parse(r.body ?? ""),
        };
    };
    Object.assign(window, { fetch });
    const context = vm.createContext({
        window, document, location, fetch, console, URL, URLSearchParams, AbortController, navigator: { userAgent: "test" }, CSS: { escape: s => s },
        localStorage: storage, sessionStorage: storage, Option: function (text, value) { const o = new Element("option"); o.textContent = text; o.value = value; return o; },
        setTimeout: (f, ms = 0) => { timers.push({ id: ++id, at: page.now + ms, f }); return id; },
        setInterval: (f, ms) => { timers.push({ id: ++id, at: page.now + ms, f, every: ms }); return id; },
        clearTimeout: i => { timers = timers.filter(t => t.id !== i); },
        clearInterval: i => { timers = timers.filter(t => t.id !== i); },
    });
    for (const script of scripts) vm.runInContext(fs.readFileSync(path.join(__dirname, "../../src/HostControl.Hub/wwwroot/js", script), "utf8"), context, { filename: script });
    await flush();
    return Object.assign(page, {
        find: s => root.querySelector(s),
        text: s => root.querySelector(s)?.textContent.replace(/\s+/g, " ").trim(),
        /** Moves the clock, running every timer that is due on the way. */
        async pass(ms) {
            const end = page.now + ms;
            for (; ;) {
                const next = timers.filter(t => t.at <= end).sort((a, b) => a.at - b.at)[0];
                if (!next) break;
                page.now = next.at;
                if (next.every) next.at += next.every; else timers = timers.filter(t => t !== next);
                next.f();
                await flush();
            }
            page.now = end;
            await flush();
        },
        flush,
    });
}

module.exports = { open };

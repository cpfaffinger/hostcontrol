// The submit spinner of app.js, with just enough DOM for it. Run: node tests/js/app.test.cjs
"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const vm = require("node:vm");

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

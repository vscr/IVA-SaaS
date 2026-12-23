"use strict";
// 22.11.2026: rezervasyon listesinde açılan satır altı detay tam yenilemede (F5, kaydedip dönüş) açık kalır.
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const source = fs.readFileSync(path.join(__dirname, "../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-reservations.js"), "utf8");

function storage() { const values = new Map(); return { values, getItem: k => values.get(k) ?? null, setItem: (k, v) => values.set(k, String(v)), removeItem: k => values.delete(k) }; }
function el(attrs = {}) {
    const classes = new Set();
    return { attrs, hidden: false, getAttribute: k => attrs[k] ?? null, setAttribute(k, v) { attrs[k] = String(v); },
        classList: { contains: k => classes.has(k), toggle(k, on) { on ? classes.add(k) : classes.delete(k); } } };
}
function page(store, ids, now = 1000000) {
    const details = {}, rows = ids.map(id => {
        const button = el({ "aria-expanded": "false", "aria-controls": "res-detail-" + id });
        const row = el({ "data-res-row": id });
        row.querySelector = s => s === "[data-res-expand]" ? button : null;
        row.closest = s => s === "tr[data-res-row]" ? row : null;
        details["res-detail-" + id] = Object.assign(el(), { hidden: true });
        return { row, button };
    });
    const handlers = {};
    const container = { addEventListener: (n, fn) => (handlers[n] ??= []).push(fn), setAttribute() {}, removeAttribute() {},
        querySelector: s => rows.find(r => s === `tr[data-res-row="${r.row.attrs["data-res-row"]}"]`)?.row ?? null,
        querySelectorAll: s => s === "tr[data-res-row].is-expanded" ? rows.filter(r => r.row.classList.contains("is-expanded")).map(r => r.row) : [] };
    const document = { getElementById: id => id === "reservation-list-container" ? container : details[id] ?? null, querySelectorAll: () => [] };
    const window = { location: { pathname: "/Admin/ReservationManagement", search: "", href: "http://x/Admin/ReservationManagement" }, addEventListener() {}, getSelection: () => "" };
    vm.runInNewContext(source, { window, document, sessionStorage: store, Date: class extends Date { static now() { return now; } }, URL, history: { pushState() {} }, fetch() {}, setTimeout });
    const click = target => (handlers.click || []).forEach(fn => fn({ target }));
    return { rows, details, click };
}
function target(row, button) { return { closest: s => s === "[data-res-expand]" ? button : s === "tr[data-res-row]" ? row : null }; }

test("açılan satır yeniden yüklemede açık gelir; kapatılan kayıttan düşer", () => {
    const store = storage();
    const first = page(store, ["7", "9"]);
    first.click(target(first.rows[1].row, first.rows[1].button));
    assert.equal(first.details["res-detail-9"].hidden, false);
    const next = page(store, ["7", "9"]);
    assert.equal(next.details["res-detail-9"].hidden, false);
    assert.equal(next.rows[1].button.attrs["aria-expanded"], "true");
    assert.equal(next.details["res-detail-7"].hidden, true);
    next.click(target(next.rows[1].row, next.rows[1].button));
    assert.equal(store.values.size, 0);
    assert.equal(page(store, ["7", "9"]).details["res-detail-9"].hidden, true);
});

test("30 dakikadan eski ya da bozuk kayıt uygulanmaz, depolama hatası listeyi bozmaz", () => {
    const store = storage();
    store.setItem("iva:res-open:/Admin/ReservationManagement", JSON.stringify({ at: 0, ids: ["9"] }));
    assert.equal(page(store, ["9"], 3000000).details["res-detail-9"].hidden, true);
    store.setItem("iva:res-open:/Admin/ReservationManagement", JSON.stringify({ at: 1000000, ids: ["9\"]"] }));
    assert.equal(page(store, ["9"]).details["res-detail-9"].hidden, true);
    const broken = { getItem() { throw Error("x"); }, setItem() { throw Error("x"); }, removeItem() { throw Error("x"); } };
    assert.doesNotThrow(() => { const p = page(broken, ["9"]); p.click(target(p.rows[0].row, p.rows[0].button)); });
});

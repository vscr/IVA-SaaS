// node --test IVA.HotelManagement.Tests/js/reservation-calendar-selection.test.js
// Üretim takvimini gerçek olay bağlarıyla çalıştırır; DOM ve ağ sınırları taklit edilir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/reservation-wizard.js'), 'utf8');
function section(start, end) {
    const a = source.indexOf(start), b = source.indexOf(end, a + start.length);
    assert.ok(a >= 0 && b > a, `Üretim kodu bölümü bulunmalı: ${start}`);
    return source.slice(a, b);
}
const calendarSource = section('// ===== MÜSAİTLİK TAKVİMİ', '// ===== ANA EYLEM ÇUBUKLARI');
const helpersSource = section('    function esc(', '    function plural(');
const paramsSource = section('    function onParamsChanged()', '    function clearSelection()');
const failureSource = section('    // ===== HATA AYRIMI', '    // ===== SAF SEÇİM');

function fixture() {
    let active = null;
    class Element {
        constructor() { this.value = ''; this.textContent = ''; this.attrs = {}; this.events = {}; this.dataset = {}; this.buttons = []; }
        setAttribute(k, v) { this.attrs[k] = v; }
        removeAttribute(k) { delete this.attrs[k]; }
        addEventListener(k, fn) { this.events[k] = fn; }
        click() { return this.events.click(); }
        focus() { active = this; }
        set innerHTML(html) {
            this.html = html;
            this.buttons = [...html.matchAll(/<button\b([^>]*)>/g)].map(match => {
                const button = new Element();
                for (const [, name, value] of match[1].matchAll(/([\w-]+)="([^"]*)"/g)) button.attrs[name] = value;
                button.dataset.calDate = button.attrs['data-cal-date'];
                button.dataset.calRoom = button.attrs['data-cal-room'];
                return button;
            }).filter(b => b.dataset.calDate);
        }
        get innerHTML() { return this.html || ''; }
        querySelectorAll(selector) { assert.equal(selector, '[data-cal-date]'); return this.buttons; }
    }
    const els = Object.fromEntries(['checkIn', 'checkOut', 'calToggle', 'calendar', 'calPrev', 'calNext', 'calRange', 'calGrid', 'calHint', 'calPriceNote', 'datesError', 'searchStatus'].map(k => [k, new Element()]));
    els.checkIn.value = '2026-11-11'; els.checkOut.value = '2026-11-12';
    const cfg = { today: '2026-11-11', maxDate: '2028-11-11' };
    const state = { adults: 2, selection: null };
    const context = vm.createContext({
        window: { MoneyFormat: require('../../IVA.HotelManagement.Web/wwwroot/js/money-format.js') },
        els, cfg, state, lang: 'tr', urls: { grid: '/grid' },
        S: { gridPickCheckout: 'Giriş: {0}. Şimdi son gecenizi seçin.', nightsSummary: '{0} gece: {1} – {2}', gridRangeOk: 'Bu aralıkta boş', gridRangePartial: 'Aralıkta dolu gece var' },
        cancel() {}, setSearchBusy() {}, clearSelection() { state.selection = null; },
        updateDatesHelp() {}, hideAlert() {}, renderSummary() {}, renderProgress() {}, announce() {},
        begin() { return {}; }, current() { return true; },
        fetch: async address => {
            const query = new URL(address, 'https://fixture.invalid').searchParams;
            const from = query.get('from');
            const date = new Date(from + 'T00:00:00');
            const nights = Array.from({ length: 14 }, (_, i) => {
                const d = new Date(date); d.setDate(d.getDate() + i);
                const iso = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
                return { date: iso, status: i === 10 ? 'booked' : i === 11 ? 'closed' : 'available', price: 5000 };
            });
            return { status: 200, json: async () => ({ from, days: 14, rooms: [101, 102, 103].map(id => ({ id, name: `IVA ${id}`, fitsGuests: true, nights })) }) };
        }
    });
    vm.runInContext(failureSource + helpersSource + paramsSource + calendarSource, context);
    const flush = () => new Promise(resolve => setImmediate(resolve));
    function button(room, date) {
        return els.calGrid.buttons.find(b => b.dataset.calRoom === String(room) && b.dataset.calDate === date);
    }
    return {
        els, state, context, flush, button,
        async open() { context.openCalendar(); await flush(); },
        pending() { return els.calGrid.buttons.filter(b => b.attrs['aria-pressed'] === 'true'); },
        active() { return active; }
    };
}

test('ilk seçim yalnız tıklanan odada işaretlenir ve odak aynı hücrede kalır', async () => {
    const f = fixture(); await f.open();
    f.button(102, '2026-11-13').click();
    assert.equal(f.pending().length, 1);
    assert.equal(f.pending()[0], f.button(102, '2026-11-13'));
    assert.equal(f.active(), f.button(102, '2026-11-13'));
    assert.equal(f.els.checkIn.value, '2026-11-11');
    assert.equal(f.state.selection, null, 'Takvim oda rezervasyonu seçmez');
});

test('başka oda satırı aralığı tamamlamaz, o odada yeni giriş seçimi başlatır', async () => {
    const f = fixture(); await f.open();
    f.button(101, '2026-11-13').click();
    f.button(103, '2026-11-15').click();
    assert.equal(f.pending().length, 1);
    assert.equal(f.pending()[0], f.button(103, '2026-11-15'));
    assert.equal(f.els.checkIn.value, '2026-11-11');
    assert.equal(f.els.checkOut.value, '2026-11-12');
    f.button(103, '2026-11-16').click();
    assert.equal(f.els.checkIn.value, '2026-11-15');
    assert.equal(f.els.checkOut.value, '2026-11-17');
});

test('aynı odada son gece seçimi ortak tarihleri günceller; aralık yalnız başlıklarda görünür', async () => {
    const f = fixture(); await f.open();
    f.button(102, '2026-11-13').click(); f.button(102, '2026-11-15').click();
    assert.equal(f.els.checkIn.value, '2026-11-13');
    assert.equal(f.els.checkOut.value, '2026-11-16');
    assert.equal(f.els.checkOut.min, '2026-11-14');
    assert.equal(f.pending().length, 0);
    assert.equal(f.active(), f.button(102, '2026-11-15'));
    const [head, body] = f.els.calGrid.innerHTML.split('<tbody>');
    assert.equal((head.match(/class="is-range"/g) || []).length, 3);
    assert.doesNotMatch(body, /is-range|is-pending/);
    assert.match(f.els.calHint.textContent, /^3 gece:/);
    assert.equal(f.state.selection, null);
});

test('aynı geceye ikinci tıklama bir gecelik konaklama oluşturur', async () => {
    const f = fixture(); await f.open();
    f.button(103, '2026-11-13').click(); f.button(103, '2026-11-13').click();
    assert.equal(f.els.checkIn.value, '2026-11-13');
    assert.equal(f.els.checkOut.value, '2026-11-14');
});

test('önceki bir geceye tıklamak giriş seçimini geri taşır', async () => {
    const f = fixture(); await f.open();
    f.button(102, '2026-11-15').click(); f.button(102, '2026-11-13').click();
    assert.equal(f.pending()[0], f.button(102, '2026-11-13'));
    assert.equal(f.els.checkOut.value, '2026-11-12');
});

test('tarih veya kişi parametresi değişince bekleyen seçim ve yönlendirme temizlenir', async () => {
    const f = fixture(); await f.open();
    f.button(102, '2026-11-13').click();
    f.els.checkIn.value = '2026-11-16'; f.els.checkOut.value = '2026-11-18';
    f.context.onParamsChanged();
    assert.equal(f.pending().length, 0);
    assert.equal(f.els.calHint.textContent, '');
    f.button(102, '2026-11-19').click();
    assert.equal(f.pending()[0], f.button(102, '2026-11-19'));
    assert.equal(f.els.checkIn.value, '2026-11-16');
});

test('14 günlük sayfa değişiminde aynı odadaki giriş korunur ve ileri sayfada tamamlanır', async () => {
    const f = fixture(); await f.open();
    f.button(103, '2026-11-23').click();
    f.els.calNext.click(); await f.flush();
    f.button(103, '2026-11-26').click();
    assert.equal(f.els.checkIn.value, '2026-11-23');
    assert.equal(f.els.checkOut.value, '2026-11-27');
    assert.equal(f.active(), f.button(103, '2026-11-26'));
});

test('dolu ve satışa kapalı geceler tıklanabilir tarih hücresi oluşturmaz', async () => {
    const f = fixture(); await f.open();
    assert.equal(f.button(102, '2026-11-21'), undefined);
    assert.equal(f.button(102, '2026-11-22'), undefined);
    assert.match(f.els.calGrid.innerHTML, /is-booked/);
    assert.match(f.els.calGrid.innerHTML, /is-closed/);
});

// node --test IVA.HotelManagement.Tests/js/reservation-wizard-failure.test.js
// H7 (29.11.2026): çizim/programlama hatası "Bağlantı kesildi" diye gizlenmez. Üretim kodunun arama ve takvim bölümleri
// gerçek catch bloklarıyla çalıştırılır; window.MoneyFormat bilerek HAZIR VERİLMEZ (eski testler onu global sağladığı
// için _BookingLayout'taki eksik betik görünmedi). Yalnız sentetik veri.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const webRoot = path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js');
const source = fs.readFileSync(path.join(webRoot, 'pages/reservation-wizard.js'), 'utf8');
const moneySource = fs.readFileSync(path.join(webRoot, 'money-format.js'), 'utf8');
function section(start, end) {
    const a = source.indexOf(start), b = source.indexOf(end, a + start.length);
    assert.ok(a >= 0 && b > a, `Üretim kodu bölümü bulunmalı: ${start}`);
    return source.slice(a, b);
}
const failureSource = section('    // ===== HATA AYRIMI', '    // ===== SAF SEÇİM');
const helpersSource = section('    function esc(', '    function plural(');
const searchSource = section('    async function runSearch(', '    function setSearchBusy(');
const calendarSource = section('// ===== MÜSAİTLİK TAKVİMİ', '// ===== ANA EYLEM ÇUBUKLARI');

const S = {
    currency: '₺',
    networkError: 'NET: Bağlantı kesildi.',
    submitError: 'GENEL: Bir hata oluştu, lütfen tekrar deneyin.',
    gridError: 'TAKVIM: Takvim yüklenemedi.',
    tooMany: 'COK: Çok fazla istek.',
    searching: 'Aranıyor', loading: 'Yükleniyor', retry: 'Tekrar dene', available: 'Boş', closed: 'Kapalı', booked: 'Dolu',
    gridPriceFor: '{0} kişi', gridPriceCap: '{0} kişi', gridRangeOk: 'Boş', gridRangePartial: 'Dolu gece var', roomsLabel: 'Odalar'
};

class Element {
    constructor() { this.value = ''; this.textContent = ''; this.attrs = {}; this.events = {}; this.dataset = {}; this.html = ''; }
    setAttribute(k, v) { this.attrs[k] = v; }
    removeAttribute(k) { delete this.attrs[k]; }
    addEventListener(k, fn) { this.events[k] = fn; }
    focus() { }
    set innerHTML(html) { this.html = html; }
    get innerHTML() { return this.html; }
    querySelectorAll() { return []; }
}

// money-format.js yerleşimdeki gibi sayfa betiğinden ÖNCE çalıştırılır (withMoneyFormat) ya da hiç yüklenmez.
function makeContext(extra, withMoneyFormat) {
    const logged = [];
    const context = vm.createContext(Object.assign({
        window: {}, S, lang: 'tr', Promise, Intl, Error, Object,
        console: { error: (...args) => logged.push(args) }
    }, extra));
    if (withMoneyFormat) vm.runInContext(moneySource, context);
    return { context, logged };
}

const okSearch = { status: 'ok', nights: 2, rooms: [{ id: 1, name: 'Oda A', totalPrice: 1400 }], ratePlans: [] };

function searchFixture({ fetchImpl, withMoneyFormat }) {
    const shown = [];
    const els = { checkIn: new Element(), checkOut: new Element(), searchStatus: new Element() };
    els.checkIn.value = '2027-03-01'; els.checkOut.value = '2027-03-03';
    const state = { adults: 2, children: 0, selection: null };
    const steps = [];
    const { context, logged } = makeContext({
        els, state, cfg: {}, urls: { search: '/Reservation/SearchRooms' }, childAgesEl: null,
        hideAlert() { }, validateDates() { return true; }, childAges() { return []; }, paramsKey() { return 'k'; },
        begin() { return { kind: 'search', id: 1 }; }, current() { return true; }, setSearchBusy() { },
        showSearchError(msg) { shown.push(msg); }, findCard() { return null; }, planOffered() { return true; },
        clearSelection() { }, writeSearchParamsToUrl() { }, renderSummary() { }, handlePreselect() { },
        goToStep(n) { steps.push(n); },
        fetch: fetchImpl
    }, withMoneyFormat);
    // Oda listesi çizimi gerçek fiyat biçimini (üretimdeki money → window.MoneyFormat.display) kullanır.
    context.renderRooms = () => { context.lastPrice = context.money(context.state.search.rooms[0].totalPrice); };
    vm.runInContext(failureSource + helpersSource + searchSource, context);
    return { context, shown, logged, steps };
}

const jsonResponse = body => ({ status: 200, ok: true, json: async () => body });

test('Failure: ağ sınırı işaretlenir, iptal aynen geçer, programlama hatası genel metne düşer', async () => {
    const { context, logged } = makeContext({});
    vm.runInContext(failureSource, context);
    const F = context.window.ReservationWizardFailure;
    const texts = { network: 'NET', generic: 'GENEL', tooMany: 'COK' };

    const rejected = await F.net(Promise.reject(new TypeError('Failed to fetch'))).catch(e => e);
    assert.equal(F.isNetwork(rejected), true);
    assert.equal(F.message(rejected, texts, 'x'), 'NET');
    const abort = Object.assign(new Error('aborted'), { name: 'AbortError' });
    assert.equal(await F.net(Promise.reject(abort)).catch(e => e), abort);
    assert.equal(F.message(F.http('grid'), texts, 'x'), 'NET');
    assert.equal(F.message({ tooMany: true }, texts, 'x'), 'COK');
    assert.equal(logged.length, 0, 'Ağ/HTTP hatası konsola programlama hatası diye yazılmaz');

    const bug = new TypeError("Cannot read properties of undefined (reading 'display')");
    assert.equal(F.isNetwork(bug), false, 'fetch dışındaki TypeError ağ hatası sayılmaz');
    assert.equal(F.message(bug, texts, 'search'), 'GENEL');
    assert.equal(logged.length, 1);
    assert.equal(logged[0][0], '[reservation-wizard] search');
    assert.equal(logged[0][1], bug, 'Konsola yalnız hata nesnesi yazılır');
});

test('MoneyFormat yüklenmemişken arama "Bağlantı kesildi" değil genel hata gösterir ve konsola yazar', async () => {
    const f = searchFixture({ fetchImpl: async () => jsonResponse(okSearch), withMoneyFormat: false });
    await f.context.runSearch({ focus: false });
    assert.equal(f.context.window.MoneyFormat, undefined, 'Test MoneyFormat varsaymaz');
    assert.deepEqual(f.shown, [S.submitError]);
    assert.ok(!f.shown.includes(S.networkError));
    assert.equal(f.logged.length, 1);
    assert.equal(f.logged[0][0], '[reservation-wizard] search');
    assert.equal(f.logged[0][1].name, 'TypeError');
    assert.ok(!JSON.stringify(f.logged[0][0]).includes('2027-03-01'), 'Konsola arama parametresi yazılmaz');
});

test('money-format.js önce yüklenince arama oda listesine geçer', async () => {
    const f = searchFixture({ fetchImpl: async () => jsonResponse(okSearch), withMoneyFormat: true });
    await f.context.runSearch({ focus: false });
    assert.deepEqual(f.shown, []);
    assert.equal(f.context.lastPrice, '₺1.400');
    assert.deepEqual(f.steps, [1]);
    assert.equal(f.logged.length, 0);
});

test('gerçek fetch reddinde ve JSON olmayan yanıtta ağ mesajı korunur', async () => {
    const rejected = searchFixture({ fetchImpl: async () => { throw new TypeError('Failed to fetch'); }, withMoneyFormat: false });
    await rejected.context.runSearch({ focus: false });
    assert.deepEqual(rejected.shown, [S.networkError]);
    assert.equal(rejected.logged.length, 0);

    const html = searchFixture({ fetchImpl: async () => ({ status: 500, ok: false, json: async () => { throw new SyntaxError('Unexpected token <'); } }), withMoneyFormat: true });
    await html.context.runSearch({ focus: false });
    assert.deepEqual(html.shown, [S.networkError]);
    assert.equal(html.logged.length, 0);

    const busy = searchFixture({ fetchImpl: async () => ({ status: 429, ok: false, json: async () => ({}) }), withMoneyFormat: true });
    await busy.context.runSearch({ focus: false });
    assert.deepEqual(busy.shown, [S.tooMany]);
});

function calendarFixture({ fetchImpl, withMoneyFormat }) {
    const els = Object.fromEntries(['checkIn', 'checkOut', 'calToggle', 'calendar', 'calPrev', 'calNext', 'calRange', 'calGrid', 'calHint', 'calPriceNote', 'datesError', 'searchStatus'].map(k => [k, new Element()]));
    els.checkIn.value = '2027-03-01'; els.checkOut.value = '2027-03-02';
    const retry = new Element();
    const { context, logged } = makeContext({
        els, cfg: { today: '2027-03-01', maxDate: '2029-03-01' }, state: { adults: 2, selection: null }, urls: { grid: '/Reservation/AvailabilityGrid' },
        $: () => retry, cancel() { }, setSearchBusy() { }, clearSelection() { }, updateDatesHelp() { }, hideAlert() { },
        renderSummary() { }, renderProgress() { }, announce() { }, onParamsChanged() { },
        begin() { return {}; }, current() { return true; },
        fetch: fetchImpl
    }, withMoneyFormat);
    vm.runInContext(failureSource + helpersSource + calendarSource, context);
    const flush = () => new Promise(resolve => setImmediate(resolve));
    return { els, context, logged, retry, async open() { context.openCalendar(); await flush(); await flush(); } };
}

const gridBody = from => ({
    from, days: 14,
    rooms: [{ id: 7, name: 'Oda B', fitsGuests: true, nights: Array.from({ length: 14 }, (_, i) => ({ date: `2027-03-${String(i + 1).padStart(2, '0')}`, status: 'available', price: 1399.5 })) }]
});
const gridFetch = async address => jsonResponse(gridBody(new URL(address, 'https://fixture.invalid').searchParams.get('from')));

test('MoneyFormat yüklenmemişken takvim çizim hatası genel metin gösterir; fetch reddinde "Takvim yüklenemedi" kalır', async () => {
    const broken = calendarFixture({ fetchImpl: gridFetch, withMoneyFormat: false });
    await broken.open();
    assert.ok(broken.els.calGrid.html.includes(S.submitError), broken.els.calGrid.html);
    assert.ok(!broken.els.calGrid.html.includes(S.gridError));
    assert.equal(broken.logged.length, 1);
    assert.equal(broken.logged[0][0], '[reservation-wizard] calendar');
    assert.equal(typeof broken.retry.events.click, 'function', 'Tekrar dene düğmesi kalır');

    const offline = calendarFixture({ fetchImpl: async () => { throw new TypeError('Failed to fetch'); }, withMoneyFormat: false });
    await offline.open();
    assert.ok(offline.els.calGrid.html.includes(S.gridError), offline.els.calGrid.html);
    assert.equal(offline.logged.length, 0);

    const ok = calendarFixture({ fetchImpl: gridFetch, withMoneyFormat: true });
    await ok.open();
    assert.ok(ok.els.calGrid.html.includes('<table class="rw-cal-table">'));
    assert.ok(ok.els.calGrid.html.includes('1.399,50'));
    assert.equal(ok.logged.length, 0);
});

test('gönderimde ağ hatası tekrar gönder akışı ve aynı gönderim kimliği korunur', () => {
    const submit = section('    async function submit(', '    // ===== YASAL METİNLER');
    // Yanıt alınamadı (fetch reddi) → ağ metni + "Tekrar gönder"; JSON olmayan gövde → ağ metni + "Tekrar gönder".
    assert.ok(submit.includes('var res = await Failure.net(fetch(urls.submit, {'));
    assert.ok(submit.includes("showAlert(S.networkError, { retry: submit, retryLabel: S.retrySubmit });"));
    assert.ok(submit.includes("showAlert(failText(err, S.networkError, 'submit'), { retry: submit, retryLabel: S.retrySubmit });"));
    // Gönderim kimliği yalnız boşsa üretilir; hata yolunda sıfırlanmaz.
    assert.ok(submit.includes('if (!els.clientRequestId.value) resetRequestId();'));
    assert.ok(!submit.slice(submit.indexOf('} catch (err) {')).includes('resetRequestId'));
});

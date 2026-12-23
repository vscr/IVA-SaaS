// node --test IVA.HotelManagement.Tests/js/admin-agency.test.js
// Acenteler (Acente A-a, 16.11.2026): çekmece adresle açılır (?id=12&tab=fiyat, ?new=1), geri tuşu çekmeceyi kapatır,
// Kapat düğmesi listeden açılmış çekmecede geçmiş kaydını geri alır, sekme/liste adresi geçmişe kayıt eklemez, liste
// süzgeci ve menü sayacı. Üretim betiği DOM olmadan yüklenir; yalnız saf yardımcılar (window.AdminAgency) çalışır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-agency.js'), 'utf8');

function load() {
    const context = { window: {}, URLSearchParams };
    vm.runInNewContext(source, context);
    return context.window.AdminAgency;
}

// Tarayıcı geçmişinin küçük bir benzeri: pushState/replaceState/back ve popstate.
function fakeBrowser(start) {
    const entries = [{ url: start, state: null }];
    let index = 0;
    const calls = [];
    const location = {
        get pathname() { return new URL(entries[index].url, 'https://otel.test').pathname; },
        get search() { return new URL(entries[index].url, 'https://otel.test').search; }
    };
    let onPop = () => {};
    const history = {
        get state() { return entries[index].state; },
        pushState(state, _, url) { calls.push(['push', url]); entries.splice(index + 1); entries.push({ url, state }); index++; },
        replaceState(state, _, url) { calls.push(['replace', url]); entries[index] = { url, state }; },
        back() { calls.push(['back']); if (index > 0) { index--; onPop(); } }
    };
    return { history, location, calls, entries: () => entries.map(e => e.url), at: () => entries[index].url, onPop: fn => { onPop = fn; } };
}

function harness(start, loadResult = true) {
    const a = load();
    const browser = fakeBrowser(start);
    const log = [];
    const router = a.createRouter({
        history: browser.history,
        location: browser.location,
        load: url => { log.push(['load', url]); return Promise.resolve(loadResult); },
        hide: () => log.push(['hide'])
    });
    browser.onPop(() => router.popstate());
    return { a, browser, router, log };
}

test('adres çekmeceyi açar: ?id=12&tab=fiyat, ?new=1; çekmecesiz adres kapalıdır', () => {
    const a = load();
    const s = a.parse('?id=12&tab=fiyat');
    assert.equal(s.id, 12);
    assert.equal(s.tab, 'fiyat');
    assert.equal(a.isOpen(s), true);
    assert.equal(a.isOpen(a.parse('?new=1')), true);
    assert.equal(a.parse('?new=1').isNew, true);
    assert.equal(a.isOpen(a.parse('')), false);
    assert.equal(a.isOpen(a.parse('?highlight=42')), false);
    assert.equal(a.parse('?highlight=42').highlight, 42);
    // Bilinmeyen sekme ya da geçersiz kimlik güvenli varsayılana düşer.
    assert.equal(a.parse('?id=12&tab=<script>').tab, 'bilgi');
    assert.equal(a.parse('?id=abc').id, null);
    assert.equal(a.parse('?id=-3').id, null);
    assert.equal(a.parse('?id=7&liste=gecmis').list, 'gecmis');
    assert.equal(a.parse('?id=7&liste=x').list, 'yaklasan');
});

test('listeden açılan çekmece geçmişe eklenir; geri tuşu çekmeceyi kapatır', async () => {
    const { browser, router, log } = harness('/Admin/Agency');
    assert.equal(await router.open('/Admin/Agency?id=12'), true);
    assert.deepEqual(browser.calls, [['push', '/Admin/Agency?id=12']]);
    assert.deepEqual(log, [['load', '/Admin/Agency?id=12']]);

    // Geri tuşu: tarayıcı önceki adrese döner ve popstate yayınlar → çekmece kapanır.
    browser.history.back();
    assert.equal(browser.at(), '/Admin/Agency');
    assert.deepEqual(log.at(-1), ['hide']);

    // İleri tuşu çekmeceli adrese döner (popstate) → o çekmece yeniden yüklenir.
    log.length = 0;
    browser.history.pushState({ agencyDrawer: true }, '', '/Admin/Agency?id=12&tab=ekstre');
    assert.equal(router.popstate(), 'load');
    assert.deepEqual(log, [['load', '/Admin/Agency?id=12&tab=ekstre']]);
});

test('Kapat: listeden açıldıysa geçmiş kaydı geri alınır (adres önceki haline döner)', async () => {
    const { browser, router, log } = harness('/Admin/Agency?q=abc');
    await router.open('/Admin/Agency?id=5&tab=fiyat');
    assert.equal(router.close(), 'back');
    assert.equal(browser.at(), '/Admin/Agency?q=abc');
    assert.deepEqual(log.at(-1), ['hide']);
    assert.deepEqual(browser.entries(), ['/Admin/Agency?q=abc', '/Admin/Agency?id=5&tab=fiyat']);
});

test('Kapat: sayfa doğrudan çekmeceli adresle açıldıysa adres yerinde temizlenir, geçmişten çıkılmaz', () => {
    const { browser, router, log } = harness('/Admin/Agency?id=9&tab=ekstre&from=2026-11-01&to=2026-11-30&highlight=4');
    assert.equal(router.close(), 'replace');
    assert.deepEqual(browser.calls, [['replace', '/Admin/Agency']]);
    assert.deepEqual(log, [['hide']]);
    assert.deepEqual(browser.entries(), ['/Admin/Agency']);
});

test('yükleme başarısızsa adres değişmez (çağıran tam sayfaya gider)', async () => {
    const { browser, router } = harness('/Admin/Agency', false);
    assert.equal(await router.open('/Admin/Agency?id=404'), false);
    assert.deepEqual(browser.calls, []);
});

test('sekme ve liste seçimi geçmişe kayıt eklemez; geri tuşu yine çekmeceyi kapatır', async () => {
    const { a, browser, router, log } = harness('/Admin/Agency');
    await router.open('/Admin/Agency?id=3');
    router.replace('/Admin/Agency?id=3&tab=rezervasyon');
    router.replace('/Admin/Agency?id=3&tab=rezervasyon&liste=gecmis');
    assert.deepEqual(browser.entries(), ['/Admin/Agency', '/Admin/Agency?id=3&tab=rezervasyon&liste=gecmis']);
    assert.equal(router.close(), 'back');
    assert.equal(browser.at(), '/Admin/Agency');
    assert.deepEqual(log.at(-1), ['hide']);
    assert.equal(a.withParam('?id=3&tab=fiyat', 'tab', 'bilgi', 'bilgi'), '?id=3');
    assert.equal(a.withParam('?id=3', 'liste', 'iptal', 'yaklasan'), '?id=3&liste=iptal');
    assert.equal(a.withoutDrawer('?id=3&tab=fiyat&liste=iptal&q=deniz&highlight=4'), '?q=deniz');
});

test('liste süzgeci: Türkçe büyük/küçük harf, Aktif / Pasif / Tümü', () => {
    const a = load();
    const active = { name: 'İzmir Tur', active: true };
    const passive = { name: 'Işık Seyahat', active: false };
    assert.equal(a.matches(active, '', 'tumu'), true);
    assert.equal(a.matches(active, 'izmir', 'tumu'), true);
    assert.equal(a.matches(passive, 'ışık', 'tumu'), true);
    assert.equal(a.matches(passive, '', 'aktif'), false);
    assert.equal(a.matches(passive, '', 'pasif'), true);
    assert.equal(a.matches(active, '', 'pasif'), false);
    assert.equal(a.matches(active, 'ankara', 'tumu'), false);
});

test('menü sayacı metni', () => {
    const a = load();
    assert.equal(a.badgeText(3), '3');
    assert.equal(a.badgeText(120), '99+');
});

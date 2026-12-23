// node --test IVA.HotelManagement.Tests/js/admin-sitesettings-payment.test.js
// Ödeme Yöntemleri (16.11.2026): IBAN'ın yazarken dörderli gruplanması ve sunucu durumundan ekranın çizimi (özet şeridi,
// çipler, anahtarlar, yalnız açık yöntemlerin süre aşımı satırları). Betik DOM olmadan yüklenir; yalnız saf yardımcılar çalışır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const p = require(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-sitesettings-payment.js'));

test('IBAN dörderli gruplanır, büyük harfe çevrilir, TR için 26 karakterde durur', () => {
    assert.equal(p.formatIban('tr330006100519786457841326'), 'TR33 0006 1005 1978 6457 8413 26');
    assert.equal(p.formatIban('TR33 0006-1005 1978'), 'TR33 0006 1005 1978');
    assert.equal(p.formatIban('TR3300061005197864578413269999'), 'TR33 0006 1005 1978 6457 8413 26');
    assert.equal(p.formatIban(''), '');
    assert.equal(p.formatIban(null), '');
    assert.equal(p.formatIban('TR3'), 'TR3');
    assert.equal(p.formatIban('TR33'), 'TR33');
    assert.equal(p.formatIban('TR330'), 'TR33 0');
});

test('TR IBAN biçimi: TR + 24 rakam', () => {
    assert.equal(p.isTurkishIban('TR33 0006 1005 1978 6457 8413 26'), true);
    assert.equal(p.isTurkishIban('TR33 0006 1005 1978 6457 8413 2'), false);
    assert.equal(p.isTurkishIban('DE89370400440532013000'), false);
    assert.equal(p.isTurkishIban('TR33 0006 1005 1978 6457 8413 2A'), false);
});

test('biçimlemeden sonra imleç aynı harf/rakamın arkasında kalır', () => {
    const formatted = p.formatIban('TR330006');
    assert.equal(formatted, 'TR33 0006');
    assert.equal(p.caretAfterFormat(formatted, 4), 4);
    assert.equal(p.caretAfterFormat(formatted, 5), 6);
    assert.equal(p.caretAfterFormat(formatted, 8), 9);
    assert.equal(p.caretAfterFormat(formatted, 0), 0);
    assert.equal(p.caretAfterFormat(formatted, 99), formatted.length);
});

test('hiçbir yöntem açık değilse uyarı çıkar, süre aşımı satırı kalmaz', () => {
    const v = p.view({ granted: false, onlineEnabled: false, cardPaused: false, bankOffered: false, payAtHotel: false, westernUnion: false });
    assert.equal(v.none, true);
    assert.deepEqual({ ...v.summary }, { card: false, bank: false, hotel: false, wu: false });
    assert.deepEqual({ ...v.timeouts }, { card: false, bank: false, wu: false, none: true });
    assert.equal(v.card.state, 'off');
    assert.match(v.card.text, /^Kapalı · misafire/);
});

test('otelde ödeme tek başına yeter ama süre aşımı satırı açmaz', () => {
    const v = p.view({ payAtHotel: true });
    assert.equal(v.none, false);
    assert.equal(v.summary.hotel, true);
    assert.equal(v.switches.hotel, true);
    assert.equal(v.timeouts.none, true);
});

test('açık yöntemlerin çipleri ve süre aşımı satırları görünür', () => {
    const v = p.view({ granted: true, onlineEnabled: true, bankOffered: true, payAtHotel: false, westernUnion: true });
    assert.deepEqual({ ...v.summary }, { card: true, bank: true, hotel: false, wu: true });
    assert.deepEqual({ ...v.chips }, { card: 'on', bank: 'on', hotel: 'off', wu: 'on' });
    assert.deepEqual({ ...v.timeouts }, { card: true, bank: true, wu: true, none: false });
    assert.equal(v.switches.bank, true);
    assert.match(v.card.text, /^Açık · misafirler/);
});

test('havale anahtarı IBAN yoksa açık görünmez (sunucu bankOffered=false döner)', () => {
    const v = p.view({ bankSwitch: true, hasIban: false, bankOffered: false });
    assert.equal(v.switches.bank, false);
    assert.equal(v.chips.bank, 'off');
    assert.equal(v.timeouts.bank, false);
});

test('kart: paket var POS yok "Hazır değil", duraklatılmış "Duraklatıldı"; düğme metni duruma göre', () => {
    const waiting = p.view({ granted: true, onlineEnabled: false, cardPaused: false });
    assert.equal(waiting.chips.card, 'waiting');
    assert.match(waiting.card.text, /^Hazır değil ·/);
    assert.equal(waiting.pause.value, 'false');
    assert.equal(waiting.pause.label, 'Kartla ödemeyi duraklat');

    const paused = p.view({ granted: true, onlineEnabled: false, cardPaused: true });
    assert.equal(paused.chips.card, 'off');
    assert.match(paused.card.text, /^Duraklatıldı ·/);
    assert.equal(paused.pause.value, 'true');
    assert.equal(paused.pause.label, 'Kartla ödemeyi yeniden aç');
});

test('ödeme yöntemleri kapalıyken acente süresinin Kaydet düğmesi görünür kalır', () => {
    const fs = require('node:fs');
    const vm = require('node:vm');
    const save = { hidden: true };
    const root = {
        querySelector(selector) { return selector === '[data-pay-timeout-save]' ? save : null; },
        querySelectorAll() { return []; }
    };
    const document = {
        getElementById(id) { return id === 'paymentSettings' ? root : id === 'paymentStateJson' ? { textContent: '{}' } : null; }
    };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-sitesettings-payment.js'), 'utf8'),
        { document });
    assert.equal(save.hidden, false);
});

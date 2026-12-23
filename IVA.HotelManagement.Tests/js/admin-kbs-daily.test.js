// node --test IVA.HotelManagement.Tests/js/admin-kbs-daily.test.js
// Günlük KBS (14.11.2026): pasaport okuma sonucu ayrımı ve toplu eklemeden sonra kalan satırlar. Üretim betiği DOM olmadan
// yüklenir; yalnız saf yardımcılar (window.KbsDaily) çalışır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-kbs-daily.js'), 'utf8');

// Betik ayrı bir vm bağlamında çalışır; dizileri bu bağlama kopyalayıp karşılaştırırız.
function load() {
    const context = { window: {} };
    vm.runInNewContext(source, context);
    return context.window.KbsDaily;
}

test('Türkçe sayı ekleri sunucudakiyle aynı', () => {
    const k = load();
    const expected = { 0: "'ı", 1: "'i", 2: "'si", 3: "'ü", 4: "'ü", 5: "'i", 6: "'sı", 7: "'si", 8: "'i", 9: "'u", 10: "'u",
        20: "'si", 30: "'u", 40: "'ı", 50: "'si", 60: "'ı", 70: "'i", 80: "'i", 90: "'ı", 100: "'ü", 1000: "'i", 12: "'si" };
    for (const [n, suffix] of Object.entries(expected)) assert.equal(k.possessive(Number(n)), suffix, n);
    assert.equal(k.added(2, 1), "2 kişiden 1'i eklendi");
    assert.equal(k.added(2, 3), '3 kişi eklendi (rezervasyonda 2 kişi)');
});

test('okuma sonucu: okundu, kontrol gerekli ve okunamadı ayrı sayılır', () => {
    const k = load();
    const results = [
        { success: true, firstName: 'John' },
        { success: true, warning: 'Bazı alanlar okunamadı: uyruk (kod: XXX).' },
        { success: false, error: 'Pasaport MRZ bölgesi okunamadı.' }
    ];
    assert.deepEqual(Array.from(results.map(k.classify)), ['ok', 'warn', 'fail']);
    assert.equal(k.classify(null), 'fail');

    assert.equal(k.readSummary({ ok: 2, warn: 0, fail: 1 }), "3 dosyadan 2'si okundu, 1'i okunamadı.");
    assert.equal(k.readSummary({ ok: 1, warn: 1, fail: 1 }), "3 dosyadan 2'si okundu, 1'i okunamadı. Okunanlardan 1'i kontrol gerektiriyor.");
    assert.equal(k.readSummary({ ok: 3, warn: 0, fail: 0 }), "3 dosyadan 3'ü okundu.");
    assert.equal(k.readSummary({ ok: 0, warn: 0, fail: 2 }), "2 dosyadan 2'si okunamadı.");
    assert.equal(k.readSummary({ ok: 0, warn: 0, fail: 1 }), 'Pasaport okunamadı.');
    assert.equal(k.readSummary({ ok: 0, warn: 0, fail: 0 }), '');
});

test('eksik satır kayda gönderilmez; uyruk listeden olmalı', () => {
    const k = load();
    const countries = { GERMANY: 'GERMANY', 'BİRLEŞİK KRALLIK': 'UNITED_KINGDOM' };
    assert.deepEqual(Array.from(k.rowProblems({ first: 'Jane', last: 'Doe', doc: 'AB1', country: 'GERMANY', birth: '1990-01-01' }, countries)), []);
    assert.deepEqual(Array.from(k.rowProblems({ first: '', last: 'Doe', doc: '', country: 'ATLANTIS', birth: '' }, countries)),
        ['Ad', 'Belge No', 'Uyruk (listeden)', 'Doğum tarihi']);
});

test('kısmi eklemede eklenen satırlar kalkar, kalanlar kullanıcının düzeltmeleriyle ve hatasıyla kalır', () => {
    const k = load();
    // Okunamayan satır kullanıcı tarafından elle dolduruldu; ikinci satır sunucuda reddedilecek.
    const fixedByUser = { first: 'Elle', last: 'Yazıldı', doc: 'X1234567', country: 'GERMANY', birth: '1991-02-03' };
    const rejected = { first: 'Hans', last: 'Müller', doc: 'P1', country: 'GERMANY', birth: '1990-01-02', note: 'kullanıcı düzeltmesi' };
    const third = { first: 'John', last: 'Smith', doc: '123456789', country: 'GERMANY', birth: '1985-01-01' };
    const sent = [fixedByUser, rejected, third].map(row => ({ row, payload: {} }));
    const response = {
        added: 2, failed: 1, errors: ['Hans Müller: Geçerli bir pasaport/belge numarası girin.'],
        results: [{ index: 0, ok: true, error: null }, { index: 1, ok: false, error: 'Geçerli bir pasaport/belge numarası girin.' }, { index: 2, ok: true, error: null }]
    };

    const outcome = k.applyBatchResult(sent, response);

    assert.deepEqual(Array.from(outcome.added), [fixedByUser, third]);
    assert.equal(outcome.failed.length, 1);
    assert.equal(outcome.failed[0].row, rejected, 'aynı satır (DOM öğesi) yerinde kalır');
    assert.equal(outcome.failed[0].row.note, 'kullanıcı düzeltmesi');
    assert.equal(outcome.failed[0].row.doc, 'P1');
    assert.equal(outcome.failed[0].error, 'Geçerli bir pasaport/belge numarası girin.');

    assert.equal(k.batchMessage('101', 3, 3, 2, 1, 1),
        "Oda 101: 3 kişiden 3'ü eklendi. 2 satır eklenemedi; satırdaki uyarıyı düzeltip yeniden kaydedin.");
    assert.equal(k.batchMessage('101', 2, 1, 1, 0, 0), "Oda 101: 2 kişiden 1'i eklendi.");
    assert.equal(k.batchMessage('101', 2, 0, 0, 1, 0), 'Oda 101: konaklayan eklenmedi. 1 satır eklenemedi; satırdaki uyarıyı düzeltip yeniden kaydedin.');
});

test('eski yanıt (satır sonucu yok): hiçbir satır kaldırılmaz', () => {
    const k = load();
    const rows = [{ a: 1 }, { b: 2 }];
    const outcome = k.applyBatchResult(rows.map(row => ({ row })), { added: 0, failed: 0, errors: ['Veri okunamadı.'] });
    assert.deepEqual(Array.from(outcome.added), []);
    assert.deepEqual(Array.from(outcome.failed.map(f => f.error)), ['Veri okunamadı.', 'Veri okunamadı.']);
});

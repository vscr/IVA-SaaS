// node --test IVA.HotelManagement.Tests/js/reservation-create.test.js
// Panel Yeni Rezervasyon (14.11.2026): kısa müsaitlik/fiyat sonucu ve alttaki özet çubuğunun metinleri. Üretim betiği
// sayfasız (document yok) yüklenir; yalnız saf yardımcılar (window.ReservationCreate) denenir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/reservation-create.js'), 'utf8');

function load() {
    const context = { window: {}, Date, Math, Number, String };
    vm.runInNewContext(source, context);
    return context.window.ReservationCreate;
}

test('tarih aralığı kısa yazılır, gece sayısı doğru', () => {
    const rc = load();
    assert.equal(rc.shortDate('2026-11-14'), '14 Kas');
    assert.equal(rc.stayRange('2026-11-14', '2026-11-17'), '14–17 Kas');
    assert.equal(rc.stayRange('2026-11-30', '2026-12-02'), '30 Kas–2 Ara');
    assert.equal(rc.nights('2026-11-14', '2026-11-17'), 3);
    assert.equal(rc.nights('2026-12-31', '2027-01-02'), 2);
    assert.equal(rc.nights('2027-03-27', '2027-03-29'), 2, 'yaz saati geçişi gece sayısını bozmaz');
    assert.equal(rc.nights('', '2026-11-17'), 0);
});

test('tutar kısa yazılır: kuruş yoksa yazılmaz, döviz kodu korunur', () => {
    const rc = load();
    assert.equal(rc.money(7500, 'TL'), '7.500 ₺');
    assert.equal(rc.money('7500.5', 'TL'), '7.500,50 ₺');
    assert.equal(rc.money(1234567.89, 'TL'), '1.234.567,89 ₺');
    assert.equal(rc.money(120, 'USD'), '120 USD');
    assert.equal(rc.money(0, 'TL'), '0 ₺');
    assert.equal(rc.money('', 'TL'), '');
    assert.equal(rc.money('abc', 'TL'), '');
});

test('oda adı seçenekten kısaltılır', () => {
    const rc = load();
    assert.equal(rc.roomName('Bungalov 1 (Oda B1)'), 'Bungalov 1');
    assert.equal(rc.roomName('Deniz Evi'), 'Deniz Evi');
});

test('sonuç: müsait, dolu (çakışan tarihlerle), takvimde kapalı', () => {
    const rc = load();
    assert.deepEqual({ ...rc.result('B1', { available: true, nights: 3, totalPrice: 7500 }, true) },
        { state: 'ok', text: 'B1 müsait · 3 gece · 7.500 ₺' });
    assert.deepEqual({ ...rc.result('B1', { available: true, nights: 3, totalPrice: 7500 }, false) },
        { state: 'ok', text: 'B1 müsait · 3 gece' }, 'döviz seçiliyse TL önerisi yazılmaz');
    assert.deepEqual({ ...rc.result('B1', { available: false, nights: 3, conflicts: [
        { checkIn: '2026-11-12', checkOut: '2026-11-15' }, { checkIn: '2026-11-16', checkOut: '2026-11-18' }] }, true) },
        { state: 'full', text: 'B1 bu tarihlerde dolu · 12–15 Kas, 16–18 Kas' });
    assert.deepEqual({ ...rc.result('B1', { available: false, nights: 3, conflicts: [] }, true) },
        { state: 'closed', text: 'B1: bu günler takvimde kapalı' });
});

// 14.11.2026 çok odalı form: oda kartı satırı, "Odalar" başlığı, ön ödeme bölmesi, alttaki çubuk ve Standart etiketi.
test('oda kartı satırı: oda adı başlıkta, satırda yalnız durum', () => {
    const rc = load();
    assert.deepEqual({ ...rc.cardResult({ available: true, nights: 3, totalPrice: 7500 }, true) }, { state: 'ok', text: 'Müsait · 3 gece · 7.500 ₺' });
    assert.deepEqual({ ...rc.cardResult({ available: false, conflicts: [{ checkIn: '2026-11-12', checkOut: '2026-11-15' }] }, true) },
        { state: 'full', text: 'Dolu · 12–15 Kas' });
    assert.deepEqual({ ...rc.cardResult({ available: false, conflicts: [] }, true) }, { state: 'closed', text: 'Bu günler takvimde kapalı' });
});

test('Odalar başlığı: "4 birimden 3\'ü müsait", iyelik eki sayıya uyar', () => {
    const rc = load();
    assert.equal(rc.availabilityText(4, 3), "4 birimden 3'ü müsait");
    assert.equal(rc.availabilityText(10, 6), "10 birimden 6'sı müsait");
    assert.equal(rc.availabilityText(12, 9), "12 birimden 9'u müsait");
    assert.equal(rc.availabilityText(50, 40), "50 birimden 40'ı müsait");
    assert.equal(rc.availabilityText(4, 4), '4 birimin hepsi müsait');
    assert.equal(rc.availabilityText(4, 0), '4 birimden hiçbiri müsait değil');
    assert.equal(rc.availabilityText(1, 1), 'Müsait');
    assert.equal(rc.availabilityText(0, 0), '');
    assert.deepEqual([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 20, 30, 100].map(rc.possessive),
        ['i', 'si', 'ü', 'ü', 'i', 'sı', 'si', 'i', 'u', 'u', 'si', 'u', 'ü']);
});

test('ön ödeme oda tutarlarına göre bölünür, toplam kuruşu kuruşuna aynı', () => {
    const rc = load();
    assert.deepEqual([...rc.splitAmount(1000, [7500, 2500])], [750, 250]);
    assert.deepEqual([...rc.splitAmount(100, [1, 1, 1])], [33.33, 33.33, 33.34]);
    assert.deepEqual([...rc.splitAmount(20.25, [346, 500])], [8.28, 11.97]);
    assert.deepEqual([...rc.splitAmount(90, [0, 0])], [45, 45], 'tutarlar 0 ise eşit');
    assert.deepEqual([...rc.splitAmount(0, [100, 200])], [0, 0]);
    for (const [amount, totals] of [[999.99, [123.45, 678.9, 1]], [0.01, [5, 5, 5]], [1234.56, [3000, 2000, 1000, 7]]]) {
        const cents = rc.splitAmount(amount, totals).reduce((sum, share) => sum + Math.round(share * 100), 0);
        assert.equal(cents, Math.round(amount * 100));
    }
});

test('alttaki çubuk: tek oda adıyla, çok oda sayıyla', () => {
    const rc = load();
    assert.equal(rc.barText(['Bungalov 1'], '2026-11-14', '2026-11-17', false), '14–17 Kas · 3 gece · Bungalov 1');
    assert.equal(rc.barText(['B1', 'B2'], '2026-11-14', '2026-11-17', false), '2 oda · 14–17 Kas · 3 gece');
    assert.equal(rc.barText(['B1', 'B2'], '2026-11-14', '2026-11-17', true), 'Dolu · 2 oda · 14–17 Kas · 3 gece');
    assert.equal(rc.barText([], '2026-11-14', '2026-11-17', false), 'Oda seçin');
    assert.equal(rc.barText(['B1'], '', '', false), 'Tarih ve oda seçin');
});

test('Standart etiketi seçili odaların kahvaltısına göre', () => {
    const rc = load();
    assert.equal(rc.standardLabel([], ['2']), 'Standart');
    assert.equal(rc.standardLabel(['2'], ['2']), 'Standart · Oda + Kahvaltı');
    assert.equal(rc.standardLabel(['1'], ['2']), 'Standart · Sadece Oda');
    assert.equal(rc.standardLabel(['1', '2'], ['2']), 'Standart · odaya göre');
});

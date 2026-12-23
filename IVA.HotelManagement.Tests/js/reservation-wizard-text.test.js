// node --test IVA.HotelManagement.Tests/js/reservation-wizard-text.test.js
// Misafir sihirbazı (15.11.2026): adım düğmesi sonraki adımı söyler, hizmet kartı bu konaklamaya eklenen tutarı
// (sunucunun stayAmount değeri) gösterir, mobil alt çubuk seçili odayı yazar. Üretim betiği sayfasız (document yok)
// yüklenir; yalnız saf metin yardımcıları (window.ReservationWizardText) denenir. Tutar JS'te hesaplanmaz.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/reservation-wizard.js'), 'utf8');

function load() {
    const context = { window: {}, Date, Math, Number, String, Object, Array };
    vm.runInNewContext(source, context);
    return context.window.ReservationWizardText;
}

const S = {
    search: 'Müsait Odaları Ara', continue: 'Devam Et',
    nextExtras: 'Ek hizmetlere geç', nextGuest: 'Misafir bilgilerine geç', nextPayment: 'Ödeme ve onaya geç',
    submitRequest: 'Rezervasyon talebini gönder', submitCard: 'Rezervasyonu oluştur ve ödemeye geç',
    perPersonNight: 'yetişkin başı / gece', fixedPerRoom: 'sabit ücret · bu oda için bir kez',
    stayAmount: 'Bu konaklama için {0}', roomsCount: '{0} oda'
};
const money = amount => '₺' + Math.round(Number(amount) || 0).toLocaleString('tr-TR');

test('adım düğmesi sonraki adımı söyler; ek hizmet yoksa misafir bilgilerine geçer', () => {
    const t = load();
    assert.equal(t.nextLabel(0, true, '', S), 'Müsait Odaları Ara');
    assert.equal(t.nextLabel(1, true, '', S), 'Ek hizmetlere geç');
    assert.equal(t.nextLabel(1, false, '', S), 'Misafir bilgilerine geç');
    assert.equal(t.nextLabel(2, true, '', S), 'Misafir bilgilerine geç');
    assert.equal(t.nextLabel(3, true, '', S), 'Ödeme ve onaya geç');
    assert.equal(t.nextLabel(4, true, 'BankTransfer', S), 'Rezervasyon talebini gönder');
    assert.equal(t.nextLabel(4, true, 'CreditCard', S), 'Rezervasyonu oluştur ve ödemeye geç');
    for (let step = 1; step <= 3; step++) assert.notEqual(t.nextLabel(step, true, '', S), 'Devam Et');
});

test('çeviri eksikse genel "Devam" yedeği kullanılır (boş düğme olmaz)', () => {
    const t = load();
    const bare = { ...S, nextExtras: undefined, nextGuest: undefined, nextPayment: undefined };
    assert.equal(t.nextLabel(1, true, '', bare), 'Devam Et');
    assert.equal(t.nextLabel(3, true, '', bare), 'Devam Et');
});

test('hizmet kartı: birim fiyat yanında sunucunun bu konaklama tutarı', () => {
    const t = load();
    // Yetişkin başı/gece: sunucu 350 × 2 yetişkin × 2 gece = 1400 döndü; JS yalnız yazar.
    assert.equal(t.extraPriceLine(350, 1, 1400, S, money), '₺350 · yetişkin başı / gece · Bu konaklama için ₺1.400');
    // Sabit: oda başına bir kez.
    assert.equal(t.extraPriceLine(500, 2, 500, S, money), '₺500 · sabit ücret · bu oda için bir kez · Bu konaklama için ₺500');
    // Tutar bilinmiyorsa (eski yanıt) yalnız birim fiyat.
    assert.equal(t.extraPriceLine(350, 1, undefined, S, money), '₺350 · yetişkin başı / gece');
    // Sıfır tutar da yazılır (ücretsiz hizmet).
    assert.equal(t.extraPriceLine(0, 2, 0, S, money), '₺0 · sabit ücret · bu oda için bir kez · Bu konaklama için ₺0');
});

test('mobil alt çubuk: tek odada oda adı, çok odada oda sayısı, seçim yoksa boş', () => {
    const t = load();
    assert.equal(t.mobileRoomLabel([{ name: 'Bungalov 1' }], S), 'Bungalov 1');
    assert.equal(t.mobileRoomLabel([{ name: 'A' }, { name: 'B' }], S), '2 oda');
    assert.equal(t.mobileRoomLabel(null, S), '');
    assert.equal(t.mobileRoomLabel([], S), '');
});

test('sonuç sayacı: birim adıyla, tekil şablon yalnız sunucu verdiyse (docs/GUEST_ROOM_CARDS.md §4)', () => {
    const t = load();
    assert.equal(t.resultCount(3, { resultCount: '{0} oda', resultCountOne: '' }), '3 oda');
    assert.equal(t.resultCount(1, { resultCount: '{0} oda', resultCountOne: '' }), '1 oda');
    const en = { resultCount: '{0} bungalows', resultCountOne: '{0} bungalow' };
    assert.equal(t.resultCount(1, en), '1 bungalow');
    assert.equal(t.resultCount(2, en), '2 bungalows');
    assert.equal(t.resultCount(0, en), '0 bungalows');
    assert.equal(t.resultCount(2, {}), '', 'çeviri yoksa boş (eski davranış)');
});

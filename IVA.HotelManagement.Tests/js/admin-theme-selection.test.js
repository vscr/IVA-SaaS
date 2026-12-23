// Panel Tema ekranı: kayıtlı seçim ile formdaki seçim (wwwroot/js/pages/admin-theme-selection.js).
// "Kullanılıyor" / "Seçildi — kaydedilmedi" / "Şu an kullanılan" rozetleri, kaydedilmemiş değişiklik ve Vazgeç planı.
// Çalıştırma: node --test IVA.HotelManagement.Tests/js/admin-theme-selection.test.js
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const sel = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'pages', 'admin-theme-selection.js'));

const saved = {
    paletteId: 'petrol', colorPrimary: '#0F4C5C', colorAccent: '#7FD1B9', colorBg: '#F4F8F9', colorSurface: '#FFFFFF',
    colorText: '#12303A', colorMuted: '#4A656D', colorBorder: '#D3E2E6', fontHeading: 'Raleway', fontBody: 'Open Sans',
    btnRadius: '9px', cardRadius: '12px', themeMode: 'dark'
};

test('kart durumu: kayıtlı + seçili, yalnız seçili, yalnız kayıtlı', () => {
    assert.equal(sel.cardState('petrol', 'petrol', 'petrol'), 'in-use');
    assert.equal(sel.cardState('sage', 'petrol', 'sage'), 'pending');
    assert.equal(sel.cardState('petrol', 'petrol', 'sage'), 'previous');
    assert.equal(sel.cardState('coral', 'petrol', 'sage'), '');
    // Eski kayıt (takım kimliği yok): kart "Kullanılıyor" görünmez; seçilen kart kaydedilmedi olarak işaretlenir.
    assert.equal(sel.cardState('petrol', '', ''), '');
    assert.equal(sel.cardState('petrol', '', 'petrol'), 'pending');

    assert.equal(sel.badgeText('in-use'), 'Kullanılıyor');
    assert.equal(sel.badgeText('pending'), 'Seçildi — kaydedilmedi');
    assert.equal(sel.badgeText('previous'), 'Şu an kullanılan');
    assert.equal(sel.badgeText(''), '');
    assert.equal(sel.badgeIcon('in-use'), 'bi-check-circle-fill');
    assert.equal(sel.badgeIcon(''), '');
    for (const text of Object.values(sel.BADGES)) assert.doesNotMatch(text, /özelleştir/i);
});

test('kaydedilmemiş değişiklik: büyük-küçük harf, #RGB dışı farklar ve köşe biçimi', () => {
    assert.equal(sel.isDirty(saved, { ...saved }), false);
    assert.equal(sel.isDirty(saved, { ...saved, colorPrimary: '#0f4c5c', btnRadius: '9' }), false);
    assert.deepEqual(sel.changedFields(saved, { ...saved, paletteId: 'sage', colorBg: '#FFFFFF', themeMode: 'light' }),
        ['paletteId', 'colorBg', 'themeMode']);
    assert.deepEqual(sel.changedFields(saved, { ...saved, fontHeading: 'Lora', cardRadius: '16px' }), ['fontHeading', 'cardRadius']);
    // Eski otel: kayıtlı takım boş, formda da boş → temiz.
    assert.equal(sel.isDirty({ ...saved, paletteId: '' }, { ...saved, paletteId: '' }), false);
    assert.ok(sel.FIELDS.includes('paletteId') && !sel.FIELDS.includes('themeId'));
});

test('Vazgeç planı: forma kayıtlı değerler yazılır, köşeler kaydırıcı için sayı', () => {
    const plan = sel.restorePlan({ ...saved, colorAccent: '#7fd1b9' });
    assert.equal(plan.values.paletteId, 'petrol');
    assert.equal(plan.values.colorAccent, '#7FD1B9');
    assert.equal(plan.values.themeMode, 'dark');
    assert.equal(plan.btnRadiusNumber, 9);
    assert.equal(plan.cardRadiusNumber, 12);
    // Geri yüklenen form kayıtlıyla aynıdır.
    assert.equal(sel.isDirty(saved, plan.values), false);
    // Takımsız eski kayıt: takım boş kalır.
    assert.equal(sel.restorePlan({ ...saved, paletteId: '' }).values.paletteId, '');
});

test('süzgeç: seçili kartı gizliyorsa "Tümü", görünüyorsa olduğu gibi', () => {
    assert.equal(sel.visibleFilter('all', 'koyu'), 'all');
    assert.equal(sel.visibleFilter('koyu', 'koyu'), 'koyu');
    assert.equal(sel.visibleFilter('acik', 'koyu'), 'all');
    assert.equal(sel.visibleFilter(undefined, 'koyu'), 'all');
});

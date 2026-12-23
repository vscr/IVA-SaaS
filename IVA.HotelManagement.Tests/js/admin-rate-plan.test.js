// node --test IVA.HotelManagement.Tests/js/admin-rate-plan.test.js
// Fiyat Planları sayfa betiği: canlı sonuç cümlesi sunucudaki RatePlanSummary ile aynı sözcükleri kullanır; rezervasyon
// sitelerindeki satış değişecekse kayıttan önce açık bir onay özeti üretilir, değişmeyecekse onay sorulmaz.
// Üretim betiği DOM olmadan yüklenir (yalnız saf işlevler); form bağları tarayıcıda denenir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-rate-plan.js'), 'utf8');

function load() {
    const context = { window: {} };
    vm.runInNewContext(source, context);
    return context.window.RatePlanPage;
}

const base = { name: 'Erken rezervasyon', isNew: false, sellBefore: false, activeBefore: true, pctBefore: '20',
    sellAfter: false, activeAfter: true, pctAfter: '20', roomTypes: 2 };

test('sonuç cümlesi: yüzde yukarı/aşağı/aynı, iade, öğün (sunucuyla aynı sözcükler)', () => {
    const page = load();
    assert.equal(page.headline(20, true, 'Kahvaltı dahil'), 'Standart fiyatın %20 fazlası · İade edilmez · Kahvaltı dahil');
    assert.equal(page.headline(-10, false, 'Kahvaltı yok'), 'Standart fiyattan %10 ucuz · İptal koşulu sezona göre · Kahvaltı yok');
    assert.equal(page.headline(0, false, ''), 'Standart fiyatla aynı · İptal koşulu sezona göre');
    assert.equal(page.priceText(12.5), 'Standart fiyatın %12,5 fazlası');
    assert.equal(page.priceText(-7.25), 'Standart fiyattan %7,25 ucuz');
});

test('sitelerdeki durum değişmiyorsa onay sorulmaz', () => {
    const page = load();
    assert.equal(page.channelChange(base), null);                                          // hiç satılmıyor
    assert.equal(page.channelChange({ ...base, pctAfter: '30' }), null);                   // satılmayan planın yüzdesi
    assert.equal(page.channelChange({ ...base, sellBefore: true, sellAfter: true }), null); // satışta, değişiklik yok
    assert.equal(page.channelChange({ ...base, sellBefore: true, sellAfter: true, pctAfter: '20.0' }), null);
    assert.equal(page.channelChange({ ...base, activeBefore: false, activeAfter: false, sellAfter: true }), null); // pasif plan
    assert.equal(page.channelChange({ ...base, isNew: true }), null);                       // yeni plan, sitelerde değil
});

test('satışa açma: ne değişecek, fiyat, etkilenen oda tipleri, mevcut rezervasyonlar', () => {
    const change = load().channelChange({ ...base, sellAfter: true });
    assert.equal(change.title, 'Rezervasyon sitelerinde satışa açılsın mı?');
    assert.equal(change.okText, 'Kaydet ve satışa aç');
    assert.match(change.message, /"Erken rezervasyon" rezervasyon sitelerinde ayrı bir fiyat seçeneği olarak satışa açılacak\./);
    assert.match(change.message, /Sitelerdeki fiyatı: Standart fiyatın %20 fazlası\./);
    assert.match(change.message, /eşlenmiş 2 oda tipi/);
    assert.match(change.message, /Standart fiyat ve diğer planlar değişmez/);
    assert.ok(change.message.endsWith('Mevcut rezervasyonlar değişmez.'));
});

test('yeni plan sitelerde satılacaksa da sorulur; kanal bağlı değilse söylenir', () => {
    const change = load().channelChange({ ...base, isNew: true, name: '', sellAfter: true, pctAfter: '-10', roomTypes: 0 });
    assert.match(change.message, /^Bu plan rezervasyon sitelerinde/);
    assert.match(change.message, /Standart fiyattan %10 ucuz/);
    assert.match(change.message, /Kanal yöneticisi henüz bağlı değil/);
});

test('satışı kapatma: işaret kalkınca ya da plan pasife alınınca', () => {
    const page = load();
    const off = page.channelChange({ ...base, sellBefore: true });
    assert.equal(off.title, 'Rezervasyon sitelerinde satış kapatılsın mı?');
    assert.match(off.message, /satışa kapatılacak\. Sitelerden silinmez/);
    assert.match(off.message, /Mevcut rezervasyonlar değişmez\./);

    const inactive = page.channelChange({ ...base, sellBefore: true, sellAfter: true, activeAfter: false });
    assert.match(inactive.message, /satışa kapatılacak \(plan pasife alınıyor\)/);

    const reactivated = page.channelChange({ ...base, sellBefore: true, activeBefore: false, sellAfter: true, activeAfter: true });
    assert.equal(reactivated.okText, 'Kaydet ve satışa aç');
});

test('satıştaki planın yüzdesi değişirse sitelerdeki fiyat değişimi gösterilir', () => {
    const change = load().channelChange({ ...base, sellBefore: true, sellAfter: true, pctAfter: '-5' });
    assert.equal(change.title, 'Sitelerdeki fiyat da değişsin mi?');
    assert.match(change.message, /Önce: Standart fiyatın %20 fazlası\. Sonra: Standart fiyattan %5 ucuz\./);
    assert.match(change.message, /Mevcut rezervasyonlar değişmez\./);
});

// 23.11.2026 Fiyatlar sayfası: form yüzdeyi işaretsiz alır; onay özetindeki "sonraki yüzde" yön + büyüklükten bulunur.
test('yön + büyüklük → işaretli yüzde (sunucudaki ApplyDirection ile aynı)', () => {
    const page = load();
    assert.equal(page.signedPercent('cheaper', '10'), -10);
    assert.equal(page.signedPercent('pricier', '15'), 15);
    assert.equal(page.signedPercent('same', '15'), 0);
});

// node --test IVA.HotelManagement.Tests/js/platform-subscription.test.js
// Platform lisans ve tahsilat sayfa betiklerinin saf kısımları (özet, Önce/Sonra, durum onayı, hazır not, hızlı dönem,
// tahsilat özeti). Ortak tarih modülü (license-dates.js) gerçek dosyadan yüklenir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const web = path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js');
const samples = JSON.parse(fs.readFileSync(path.join(__dirname, 'license-period-samples.json'), 'utf8'));
const policy = { warningDays: samples.warningDays, graceDays: samples.graceDays };

function load(page, name) {
    const context = { window: {}, Date, Math, Number, String };
    vm.runInNewContext(fs.readFileSync(path.join(web, 'license-dates.js'), 'utf8'), context);
    vm.runInNewContext(fs.readFileSync(path.join(web, 'pages', page), 'utf8'), context);
    return context.window[name];
}
const texts = s => s.items.map(i => i.text);

test('özet: süre, uyarı başlangıcı ve tolerans sonu SubscriptionPolicy örnekleriyle aynı', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    const s = P.summarize({ start: '2026-01-01', end: '2026-12-31', state: 'Active', today: '2026-11-15' }, policy);
    assert.equal(s.error, '');
    const all = texts(s).join('\n');
    assert.match(all, /Süre: 365 gün · 12 ay \(01\.01\.2026 – 31\.12\.2026/);
    assert.match(all, /Yenileme uyarısı 18 Aralık 2026, Cuma günü başlar \(son 14 gün\)/);
    assert.match(all, /14 gün tolerans 14 Ocak 2027, Perşembe günü biter; 15\.01\.2027 itibarıyla panel salt okunur/);
    assert.doesNotMatch(all, /o güne kadar/, 'başlamış dönemde ileri başlangıç uyarısı yok');
});

test('özet: ileri başlangıç salt okunur uyarısı, ters tarih sunucu metniyle hata, askı/iptal uyarısı', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    const future = P.summarize({ start: '2027-01-01', end: '2027-12-31', state: 'Active', today: '2026-11-15' }, policy);
    assert.ok(texts(future).some(t => t === 'Dönem 1 Ocak 2027, Cuma günü başlar; o güne kadar panel salt okunur.'));
    const wrong = P.summarize({ start: '2027-01-02', end: '2027-01-01', state: 'Active', today: '2026-11-15' }, policy);
    assert.equal(wrong.error, 'Dönem sonu başlangıçtan önce olamaz.');
    assert.equal(wrong.items.length, 0);
    const sameDay = P.summarize({ start: '2027-01-01', end: '2027-01-01', state: 'Active', today: '2026-11-15' }, policy);
    assert.equal(sameDay.error, '', 'aynı gün başlayıp biten dönem geçerli (sunucu da kabul eder)');
    assert.match(texts(sameDay).join('\n'), /uyarısı 1 Ocak 2027, Cuma günü başlar/, 'kısa dönemde uyarı başlangıçtan önce gösterilmez');
    const suspended = P.summarize({ start: '2026-01-01', end: '2026-12-31', state: 'Suspended', today: '2026-11-15' }, policy);
    assert.ok(suspended.items.some(i => i.tone === 'danger' && /Askıda/.test(i.text)));
    const expired = P.summarize({ start: '2025-01-01', end: '2025-12-31', state: 'Active', today: '2026-11-15' }, policy);
    assert.ok(expired.items.some(i => i.tone === 'danger' && /toleransı/.test(i.text)));
    const grace = P.summarize({ start: '2026-01-01', end: '2026-11-10', state: 'Active', today: '2026-11-15' }, policy);
    assert.ok(grace.items.some(i => i.tone === 'warn' && /tolerans süresinde/.test(i.text)));
    assert.deepEqual(P.summarize({ start: '', end: '2026-12-31', state: 'Active', today: '2026-11-15' }, policy).items.length, 0);
});

test('özet gün sayılarını sayfadan alır (betikte sabit yok)', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    const s = P.summarize({ start: '2026-01-01', end: '2026-12-31', state: 'Active', today: '2026-11-15' }, { warningDays: 7, graceDays: 3 });
    assert.match(texts(s).join('\n'), /25 Aralık 2026, Cuma günü başlar \(son 7 gün\)/);
    assert.match(texts(s).join('\n'), /3 gün tolerans 3 Ocak 2027, Pazar günü biter/);
    const source = fs.readFileSync(path.join(web, 'pages', 'platform-subscription.js'), 'utf8').replace(/\/\/.*$/gm, '');
    assert.doesNotMatch(source, /\b14\b/);
});

test('hızlı dönem: +ay dönem sonunu uzatır, sonu yoksa başlangıçtan; bugünden başlat', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    const today = '2026-11-15';
    assert.deepEqual({ ...P.extend({ start: '2026-01-01', end: '2026-12-31', today }, 12) }, { start: '2026-01-01', end: '2027-12-31' });
    assert.deepEqual({ ...P.extend({ start: '2027-01-01', end: '2027-01-31', today }, 1) }, { start: '2027-01-01', end: '2027-02-28' });
    assert.deepEqual({ ...P.extend({ start: '2028-01-01', end: '2028-01-31', today }, 1) }, { start: '2028-01-01', end: '2028-02-29' });
    assert.deepEqual({ ...P.extend({ start: '2027-01-01', end: '', today }, 12) }, { start: '2027-01-01', end: '2027-12-31' });
    assert.deepEqual({ ...P.extend({ start: '', end: '', today }, 1) }, { start: '2026-11-15', end: '2026-12-14' });
    assert.deepEqual({ ...P.startToday({ start: '2025-01-01', end: '2025-12-31', today }) }, { start: '2026-11-15', end: '2027-11-14' });
    assert.deepEqual({ ...P.startToday({ start: '2025-01-01', end: '2027-03-31', today }) }, { start: '2026-11-15', end: '2027-03-31' });
});

test('Önce/Sonra yalnız değişen alanları verir; ilk lisansta hepsi', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    const before = { start: '2026-01-01', end: '2026-12-31', fee: '12000.00', state: 'Active' };
    assert.deepEqual(P.diffRows(before, { ...before, fee: '12000' }).length, 0);
    const renewed = P.diffRows(before, { ...before, end: '2027-12-31', fee: '13500' });
    assert.deepEqual(JSON.parse(JSON.stringify(renewed)), [
        { field: 'Dönem', from: '01.01.2026 – 31.12.2026', to: '01.01.2026 – 31.12.2027' },
        { field: 'Ücret', from: '12.000,00 TL', to: '13.500,00 TL' }
    ]);
    const first = P.diffRows(null, { start: '2027-01-01', end: '2027-12-31', fee: '1999.95', state: 'Active' });
    assert.equal(first.map(r => r.field).join(','), 'Dönem,Ücret,Durum');
    assert.ok(first.every(r => r.from === '—'));
    assert.equal(P.diffRows(before, { ...before, state: 'Cancelled' })[0].to, 'İptal');
});

test('askı/iptale geçişte düğme metni değişir ve onay sorulur; zaten askıdaysa sorulmaz', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    assert.deepEqual({ ...P.stateIntent('Active', 'Active') }, { danger: false, button: 'Lisansı kaydet', warning: null, confirm: null });
    const suspend = P.stateIntent('Active', 'Suspended');
    assert.equal(suspend.button, 'Askıya al ve kaydet');
    assert.equal(suspend.danger, true);
    assert.match(suspend.confirm, /askıya alınacak/);
    const cancel = P.stateIntent(null, 'Cancelled');
    assert.equal(cancel.button, 'İptal et ve kaydet');
    assert.match(cancel.confirm, /iptal edilecek/);
    const stay = P.stateIntent('Suspended', 'Suspended');
    assert.equal(stay.confirm, null);
    assert.equal(stay.button, 'Lisansı kaydet');
    assert.match(stay.warning.title, /askıda kalır/);
});

test('hazır not yazılanı silmez: boşsa yazar, varsa ekler, tekrarı eklemez, 500 karakteri aşmaz', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    assert.equal(P.appendReason('', 'Yıllık yenileme'), 'Yıllık yenileme');
    assert.equal(P.appendReason('  ', 'Ödeme alındı'), 'Ödeme alındı');
    assert.equal(P.appendReason('Havale 12.11', 'Ödeme alındı'), 'Havale 12.11; Ödeme alındı');
    assert.equal(P.appendReason('Dekont geldi.', 'Ödeme alındı'), 'Dekont geldi. Ödeme alındı');
    assert.equal(P.appendReason('yıllık yenileme yapıldı', 'Yıllık yenileme'), 'yıllık yenileme yapıldı');
    const long = 'x'.repeat(495);
    assert.equal(P.appendReason(long, 'Ödeme gecikti', 500), long);
});

test('ücret yardımı TL biçimi ve aylık karşılık; virgüllü tutar uyarı', () => {
    const P = load('platform-subscription.js', 'PlatformSubscription');
    assert.deepEqual({ ...P.feeHelp('12000', '2027-01-01', '2027-12-31') }, { ok: true, text: '12.000,00 TL · aylık ≈ 1.000,00 TL' });
    assert.deepEqual({ ...P.feeHelp('1999.95', '2027-01-01', '2027-01-10') }, { ok: true, text: '1.999,95 TL' });
    assert.equal(P.feeHelp('1,23', '2027-01-01', '2027-12-31').ok, false);
    assert.equal(P.feeHelp('-5', '2027-01-01', '2027-12-31').ok, false);
    assert.equal(P.feeHelp('0', '2027-01-01', '2027-12-31').text, '0,00 TL');
});

test('tahsilat: ileri tarih uyarısı, tutar yardımı ve kaydetmeden önce özet', () => {
    const B = load('platform-billing.js', 'PlatformBilling');
    assert.equal(B.dayError('2026-11-16', '2026-11-15'), 'İleri tarihli tahsilat kaydedilemez.');
    assert.equal(B.dayError('2026-11-15', '2026-11-15'), '');
    assert.deepEqual({ ...B.amountHelp('12000') }, { ok: true, text: '12.000,00 TL' });
    assert.equal(B.amountHelp('0').ok, false);
    assert.equal(B.amountHelp('1,5').ok, false);
    assert.equal(B.summary({ amount: '12000', day: '2026-11-15', method: 'BankTransfer', periodStart: '2027-01-01', periodEnd: '2027-12-31' }),
        '12.000,00 TL tahsilat · Havale/EFT · 15 Kasım 2026, Pazar · lisans dönemi 01.01.2027 – 31.12.2027');
    assert.equal(B.summary({ amount: '', day: '2026-11-15', method: 'Cash' }), '');
});

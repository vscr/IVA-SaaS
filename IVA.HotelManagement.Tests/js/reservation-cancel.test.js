// node --test IVA.HotelManagement.Tests/js/reservation-cancel.test.js
// Panel iptal penceresi (fiyat uçtan uca testi H3, 24.11.2026): pencere rezervasyonda dondurulan koşulu ilk satırda
// hatırlatır (iade edilmez, ücretsiz iptal son günü, süre geçti). Hatırlatma sunucudan gelir (data-terms,
// CancellationTermsReminder.Panel); seçenekler ve iptal/iade sonucu değişmez. Üretim betiği sayfasız yüklenir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/reservation-cancel.js'), 'utf8');

function load(answer) {
    const calls = [];
    const PanelDialog = {
        confirm: (message, opts) => { calls.push({ kind: 'confirm', message, opts }); return Promise.resolve(answer.confirm); },
        choose: (message, opts) => { calls.push({ kind: 'choose', message, opts }); return Promise.resolve(answer.choose); }
    };
    const context = { window: {}, PanelDialog, Number, String, Promise };
    vm.runInNewContext(source, context);
    return { ask: context.window.ReservationCancel.ask, calls };
}

const NR = 'Bu rezervasyon iade edilmez: ücretsiz iptal yok, ön ödeme ₺6.203,00.';
const FREE = 'Ücretsiz iptal 7 Şubat 2027 tarihine kadar; bugün iptal ücretsiz. Ön ödeme ₺2.800,00.';
const PASSED = 'Ücretsiz iptal süresi geçti (son gün 7 Şubat 2027). Ön ödeme ₺2.800,00.';

test('ödemesiz tek oda: iade edilmez koşulu pencerenin ilk satırı, sonuç aynı', async () => {
    const { ask, calls } = load({ confirm: true });
    const result = await ask({ roomPaid: 0, groupOpen: 1, groupPaid: 0, cardPaid: false, advice: 'NonRefundable', freeUntil: '', terms: NR });
    assert.deepEqual({ ...result }, { refund: false, wholeGroup: false });
    assert.equal(calls.length, 1);
    const lines = calls[0].message.split('\n');
    assert.equal(lines[0], NR);
    assert.match(lines[1], /^Bu rezervasyon iptal edilecek ve oda geceleri satışa açılacak\./);
    assert.equal(calls[0].opts.okText, 'İptal et');
});

test('ödemesiz tek oda: ücretsiz iptal son günü ve süresi geçti durumu', async () => {
    let r = load({ confirm: true });
    await r.ask({ roomPaid: 0, groupOpen: 1, cardPaid: false, advice: 'FreeCancellation', freeUntil: '07.02.2027', terms: FREE });
    assert.equal(r.calls[0].message.split('\n')[0], FREE);

    r = load({ confirm: false });
    const cancelled = await r.ask({ roomPaid: 0, groupOpen: 1, cardPaid: false, advice: 'AfterFreeCancellation', freeUntil: '07.02.2027', terms: PASSED });
    assert.equal(cancelled, null, 'vazgeçince iptal yok');
    assert.equal(r.calls[0].message.split('\n')[0], PASSED);
});

test('koşul kaydı olmayan rezervasyon: pencere eskisi gibi', async () => {
    const { ask, calls } = load({ confirm: true });
    await ask({ roomPaid: 0, groupOpen: 1, cardPaid: false, advice: 'NotRecorded', freeUntil: '', terms: '' });
    assert.equal(calls[0].message, 'Bu rezervasyon iptal edilecek ve oda geceleri satışa açılacak. E-posta bildirimleri açıksa misafire iptal e-postası gönderilir.');
});

test('kartla ödenmiş ve grup pencereleri de koşulu önce söyler; seçenekler değişmez', async () => {
    let r = load({ choose: 'cancel' });
    const paid = await r.ask({ roomPaid: 1000, groupOpen: 1, cardPaid: true, advice: 'NonRefundable', freeUntil: '', terms: NR });
    assert.deepEqual({ ...paid }, { refund: false, wholeGroup: false });
    assert.equal(r.calls[0].message.split('\n')[0], NR);
    assert.deepEqual([...r.calls[0].opts.choices].map(c => c.value), ['refund', 'cancel']);

    r = load({ choose: 'room' });
    const group = await r.ask({ roomPaid: 0, groupOpen: 2, groupPaid: 0, cardPaid: false, advice: 'FreeCancellation', freeUntil: '07.02.2027', terms: FREE });
    assert.deepEqual({ ...group }, { refund: false, wholeGroup: false });
    const lines = r.calls[0].message.split('\n');
    assert.equal(lines[0], FREE);
    assert.equal(lines[1], 'Bu oda 2 odalı bir grup rezervasyonunun parçası.');
    assert.deepEqual([...r.calls[0].opts.choices].map(c => c.value), ['room', 'group']);
});

test('detay sayfası koşulu düğmenin data-terms alanından verir', () => {
    assert.match(source, /terms: button\.dataset\.terms/);
    const view = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Admin/Reservations/Detail.cshtml'), 'utf8');
    assert.match(view, /CancellationTermsReminder\.Panel\(\s*Model\.NonRefundable, Model\.FreeCancellationUntil, Model\.PrepaymentAmount, HotelTime\(DateTime\.UtcNow\)\)/);
    assert.match(view, /data-terms="@cancelTerms"/);
});

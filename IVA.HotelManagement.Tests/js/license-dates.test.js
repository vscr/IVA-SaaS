// node --test IVA.HotelManagement.Tests/js/license-dates.test.js
// Platform lisans/tahsilat ekranlarının ortak tarih ve tutar hesabı (wwwroot/js/license-dates.js). Uyarı/tolerans
// örnekleri license-period-samples.json'dadır; aynı tabloyu C# tarafı SubscriptionPolicy.Evaluate ile doğrular
// (SubscriptionPolicyTests.SharedLicenseSamplesMatchEvaluateAndJsConstants).
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const web = path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js');
const samples = JSON.parse(fs.readFileSync(path.join(__dirname, 'license-period-samples.json'), 'utf8'));

function load() {
    const context = { window: {}, Date, Math, Number, String };
    vm.runInNewContext(fs.readFileSync(path.join(web, 'license-dates.js'), 'utf8'), context);
    return context.window.LicenseDates;
}

test('dönem sonu dahil: 1 Ocak + 1 yıl 31 Aralık, artık yılda 366 gün', () => {
    const D = load();
    for (const s of samples.periodEnd) {
        assert.equal(D.periodEnd(s.start, s.months), s.end, s.start + ' + ' + s.months);
        assert.equal(D.daysInclusive(s.start, s.end), s.days, s.start);
    }
    assert.equal(D.durationText('2027-01-01', '2027-12-31'), '365 gün · 12 ay');
    assert.equal(D.durationText('2028-01-01', '2028-12-31'), '366 gün · 12 ay');
    assert.equal(D.durationText('2027-01-01', '2028-02-04'), '400 gün · 13 ay 4 gün');
    assert.equal(D.durationText('2027-01-01', '2027-01-20'), '20 gün');
    assert.equal(D.durationText('2027-01-01', '2027-01-01'), '1 gün');
});

test('yenileme dönem sonunu uzatır; 31 Ocak + 1 ay Şubat sonu, ay sonu ay sonunda kalır', () => {
    const D = load();
    for (const s of samples.extendEnd) assert.equal(D.extendEnd(s.end, s.months), s.next, s.end + ' + ' + s.months);
    // Art arda uzatma birikir: 31 Ocak → 28 Şubat → 31 Mart (ay sonunda kalır).
    assert.equal(D.extendEnd(D.extendEnd('2027-01-31', 1), 1), '2027-03-31');
    assert.equal(D.addMonths('2027-01-31', 1), '2027-02-28');
    assert.equal(D.addMonths('2027-12-15', 1), '2028-01-15');
    assert.equal(D.addMonths('2027-03-31', -1), '2027-02-28');
});

test('uyarı ve tolerans günleri SubscriptionPolicy örnekleriyle aynı (sabitler sayfadan gelir)', () => {
    const D = load();
    assert.ok(samples.warningDays > 0 && samples.graceDays > 0);
    for (const s of samples.policy) {
        const p = D.policyDates(s.end, samples.warningDays, samples.graceDays);
        assert.deepEqual({ ...p }, { warningStart: s.warningStart, graceEnd: s.graceEnd, readOnlyFrom: s.readOnlyFrom }, s.end);
    }
    // Sabit yazılmaz: farklı gün sayısı farklı sonuç verir.
    assert.equal(D.policyDates('2027-12-31', 7, 3).warningStart, '2027-12-25');
    assert.equal(D.policyDates('2027-12-31', 7, 3).graceEnd, '2028-01-03');
    const source = fs.readFileSync(path.join(web, 'license-dates.js'), 'utf8');
    assert.doesNotMatch(source.replace(/\/\/.*$/gm, ''), /\b14\b/, 'uyarı/tolerans gün sayısı betikte yazılmaz');
});

test('tarih yazıyla Türkçe ve gün adıyla; geçersiz tarih boş', () => {
    const D = load();
    assert.equal(D.formatLong('2027-01-01'), '1 Ocak 2027, Cuma');
    assert.equal(D.formatLong('2026-11-15'), '15 Kasım 2026, Pazar');
    assert.equal(D.formatLong('2028-02-29'), '29 Şubat 2028, Salı');
    assert.equal(D.formatShort('2027-03-05'), '05.03.2027');
    assert.equal(D.formatLong('2027-02-29'), '');
    assert.equal(D.formatLong(''), '');
    assert.equal(D.valid('2027-13-01'), false);
});

test('tutar sunucu biçiminde (12.000,00) ve nokta ondalıklı alan değeri; aylık karşılık', () => {
    const D = load();
    assert.equal(D.formatMoney(12000), '12.000,00');
    assert.equal(D.formatMoney(1999.95), '1.999,95');
    assert.equal(D.formatMoney(-1999.95), '-1.999,95');
    assert.equal(D.formatMoney(1234567.5), '1.234.567,50');
    assert.equal(D.formatMoney(0), '0,00');
    assert.equal(D.parseAmount('1999.95'), 1999.95);
    assert.ok(Number.isNaN(D.parseAmount('1,23')));
    assert.ok(Number.isNaN(D.parseAmount('1.234')));
    assert.ok(Number.isNaN(D.parseAmount('')));
    assert.equal(D.amountValue(1999.95), '1999.95');
    assert.equal(D.formatMoney(D.monthlyFee(12000, '2027-01-01', '2027-12-31')), '1.000,00');
    assert.equal(D.formatMoney(D.monthlyFee(3000, '2027-01-31', '2027-04-30')), '1.000,00');
});

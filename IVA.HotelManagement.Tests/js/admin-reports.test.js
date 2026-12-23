// node --test IVA.HotelManagement.Tests/js/admin-reports.test.js
// Raporlar (16.11.2026 tasarım): grafik etiketleri ve "veri yok" kararı. Üretim betiği DOM olmadan yüklenir;
// yalnız saf yardımcılar (window.AdminReports) çalışır, grafik çizimi atlanır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-reports.js'), 'utf8');

function load() {
    const context = { window: {}, Intl, Number, String, Math };
    vm.runInNewContext(source, context);
    return context.window.AdminReports;
}

test('DOM yokken yalnız yardımcılar yüklenir', () => {
    const r = load();
    assert.ok(r);
    assert.equal(typeof r.periodLabel, 'function');
});

test('ay etiketi eski grafikle aynı: ilk harf büyük, üç harf; tüm yıllarda yıl adı aynen', () => {
    const r = load();
    assert.equal(r.periodLabel('ocak', true), 'Oca');
    assert.equal(r.periodLabel('şubat', true), 'Şub');
    assert.equal(r.periodLabel('ağustos', true), 'Ağu');
    assert.equal(r.periodLabel('2025', false), '2025');
    assert.equal(r.periodLabel('', true), '');
});

test('tutar biçimi tr-TR; eksen kısaltması bin/milyon', () => {
    const r = load();
    assert.equal(r.formatMoney(1234.5), '₺1.234,50');
    assert.equal(r.formatMoney(null), '₺0,00');
    assert.equal(r.formatMoneyShort(950), '₺950');
    assert.match(r.formatMoneyShort(12000), /^₺12\s?B$/);
    assert.match(r.formatMoneyShort(1250000), /^₺1,3\s?Mn$/);
});

test('tüm değerler sıfırsa grafik yerine "veri yok"', () => {
    const r = load();
    assert.equal(r.hasValues([], ['revenue']), false);
    assert.equal(r.hasValues([{ revenue: 0, expense: 0 }, { revenue: 0, expense: 0 }], ['revenue', 'expense']), false);
    assert.equal(r.hasValues([{ revenue: 0, expense: 11 }], ['revenue', 'expense']), true);
    assert.equal(r.hasValues([{ net: -25 }], ['net']), true);
    assert.equal(r.hasValues([{ revenue: null }], ['revenue']), false);
});

test('tutar tercihi Bugün ile aynı anahtarda ve depolama hatasında gizli',()=>{
    const r=load();let key;
    assert.equal(r.financeShown({getItem:k=>{key=k;return '1';}}),true);
    assert.equal(key,'pms_dash_fin_shown');
    assert.equal(r.financeShown({getItem:()=>null}),false);
    assert.equal(r.financeShown({getItem:()=>{throw Error('blocked');}}),false);
});

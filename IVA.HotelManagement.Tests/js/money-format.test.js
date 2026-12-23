'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const money = require('../../IVA.HotelManagement.Web/wwwroot/js/money-format.js');
test('tam sayı, kuruş, sıfır, negatif ve büyük tutarlar tr-TR gösterilir', () => {
    for (const [amount, expected] of [[1400, '1.400'], [1399.5, '1.399,50'], [700.25, '700,25'],
        [0, '0'], [-1399.5, '-1.399,50'], [-1400, '-1.400'], [1234567890123.45, '1.234.567.890.123,45']])
        assert.equal(money.display(amount), expected);
});
test('formatPrice bütün dillerde TL kuruşunu korur; USD ve SAR dönüşüm biçimleri aynıdır', () => {
    const src = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/site.js'), 'utf8');
    const fn = src.slice(src.indexOf('window.formatPrice ='), src.indexOf('// ===== SAYFA FİYATLARINA'));
    const window = { MoneyFormat: money, exchangeRates: { usd: 0.03, sar: 0.1 } };
    vm.runInNewContext(fn, { window });
    assert.equal(window.formatPrice(1399.5, 'tr', '₺'), '₺1.399,50');
    assert.equal(window.formatPrice(1399.5, 'en', '₺'), '₺1.399,50 <span class="price-fx">(~$42)</span>');
    assert.equal(window.formatPrice(1399.5, 'ar', '₺'), '₺1.399,50 <span class="price-fx">(~&#xFDFC;١٤٠)</span>');
    assert.equal(window.formatPrice(1400, 'tr', '₺'), '₺1.400');
});

test('oda ve sihirbazın üretim para işlevleri kuruşu korur', () => {
    for (const [file, name] of [['pages/room-details.js', 'formatMoney'], ['pages/reservation-wizard.js', 'money'], ['pages/reservation-wizard.js', 'shortMoney']]) {
        const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js', file), 'utf8');
        const start = source.indexOf('    function ' + name + '(');
        const end = source.indexOf('\n    }', start) + 6;
        assert.ok(start >= 0 && end > start);
        const context = { window: { MoneyFormat: money }, currencySymbol: '₺', S: { currency: '₺' } };
        vm.runInNewContext(source.slice(start, end), context);
        assert.equal(context[name](1399.5), (name === 'shortMoney' ? '' : '₺') + '1.399,50');
        assert.equal(context[name](1400), (name === 'shortMoney' ? '' : '₺') + '1.400');
    }
});

test('panel gün ayrıntısı kuruşu kaybetmez', () => {
    // 26.11.2026: gün bilgi penceresi admin-calendar-sheet.js'te; admin-calendar.js fiyatı MoneyFormat.display ile verir.
    const sheet = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-calendar-sheet.js');
    const page = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-calendar.js'), 'utf8');
    assert.ok(page.includes('money: window.MoneyFormat.display'));
    for (const [price, expected] of [[1399.5, '₺1.399,50'], [1400, '₺1.400']]) {
        const html = sheet.renderDay({ status: 'available', price, date: '2027-01-01', roomName: 'Test', roomId: '1' },
            { staffOnly: true, money: money.display });
        assert.ok(html.includes('<strong>' + expected + '</strong>'), html);
    }
});

test('sihirbazın yüzde metni diline göre kalır', () => {
    const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/reservation-wizard.js'), 'utf8');
    const start = source.indexOf('    function pct('), end = source.indexOf('    function planOptions', start);
    for (const [lang, expected] of [['tr', '1,5'], ['en', '1.5'], ['ar', '١٫٥']]) {
        const context = { lang };
        vm.runInNewContext(source.slice(start, end), context);
        assert.equal(context.pct(1.5), expected);
    }
});

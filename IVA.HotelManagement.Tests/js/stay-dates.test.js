// node --test IVA.HotelManagement.Tests/js/stay-dates.test.js
// Panel rezervasyon formlarının (Yeni Rezervasyon, Düzenle) ortak ters tarih uyarısı: üretim betiği gerçek olay
// bağlarıyla çalıştırılır, alanlar taklit edilir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/stay-dates.js'), 'utf8');
const message = 'Çıkış tarihi girişten sonra olmalı.';

function field(value) {
    const classes = new Set();
    return {
        value, min: '', attrs: {}, events: {}, validity: '', textContent: '',
        classList: { toggle(name, on) { if (on) classes.add(name); else classes.delete(name); }, contains: name => classes.has(name) },
        setAttribute(k, v) { this.attrs[k] = v; },
        removeAttribute(k) { delete this.attrs[k]; },
        setCustomValidity(text) { this.validity = text; },
        addEventListener(type, fn) { this.events[type] = fn; },
        fire(type) { this.events[type](); }
    };
}

function load() {
    const context = { window: {}, Date };
    vm.runInNewContext(source, context);
    return context.window.StayDates;
}

test('ters çıkış tarihi alanın altında yazılır ve form gönderilmez; düzeltince temizlenir', () => {
    const StayDates = load();
    const checkIn = field('2027-11-23'), checkOut = field('2027-11-24'), error = field('');
    let changes = 0;
    const dates = StayDates.bind(checkIn, checkOut, error, () => changes++);

    checkOut.value = '2027-11-22';
    checkOut.fire('input');
    assert.equal(error.textContent, message);
    assert.equal(checkOut.validity, message);
    assert.ok(checkOut.classList.contains('is-invalid'));
    assert.equal(checkOut.attrs['aria-invalid'], 'true');
    assert.equal(dates.invalid(), true);
    assert.equal(changes, 0, 'yazarken fiyat sorulmaz');

    checkOut.value = '2027-11-25';
    checkOut.fire('change');
    assert.equal(error.textContent, '');
    assert.equal(checkOut.validity, '');
    assert.ok(!checkOut.classList.contains('is-invalid'));
    assert.equal(checkOut.attrs['aria-invalid'], undefined);
    assert.equal(changes, 1);
});

test('aynı gün çıkış da terstir; mesaj sunucudakiyle aynı', () => {
    const StayDates = load();
    assert.equal(StayDates.message, message);
    const checkIn = field('2027-11-23'), checkOut = field('2027-11-23'), error = field('');
    StayDates.bind(checkIn, checkOut, error).show();
    assert.equal(error.textContent, message);
});

test('giriş ileri alınınca çıkışın en erkeni ertesi gün olur ve geride kalan çıkış öne çekilir', () => {
    const StayDates = load();
    const checkIn = field('2027-11-23'), checkOut = field('2027-11-24'), error = field('');
    let changes = 0;
    StayDates.bind(checkIn, checkOut, error, () => changes++);

    checkIn.value = '2027-12-31';
    checkIn.fire('change');
    assert.equal(checkOut.min, '2028-01-01');
    assert.equal(checkOut.value, '2028-01-01');
    assert.equal(error.textContent, '');
    assert.equal(changes, 1);
});

test('hata alanı verilmezse yalnız tarayıcı doğrulaması kurulur', () => {
    const StayDates = load();
    const checkIn = field('2027-11-23'), checkOut = field('2027-11-20');
    const dates = StayDates.bind(checkIn, checkOut, null);
    checkOut.fire('change');
    assert.equal(checkOut.validity, message);
    assert.equal(dates.invalid(), true);
});

test('bitiş günü dahil aralıkta (Fiyat ve Satış Takvimi) aynı gün geçerli, önceki gün ters; mesaj o formun metni', () => {
    const StayDates = load();
    const own = 'Bitiş tarihi başlangıçtan önce olamaz.';
    const start = field('2027-11-23'), end = field('2027-11-23'), error = field('');
    const dates = StayDates.bind(start, end, error, null, { sameDay: true, message: own });
    assert.equal(dates.show(), false);
    assert.equal(error.textContent, '');

    end.value = '2027-11-22';
    end.fire('input');
    assert.equal(error.textContent, own);
    assert.equal(end.validity, own);

    start.value = '2027-11-20';
    start.fire('change');
    assert.equal(end.min, '2027-11-20');
    assert.equal(end.value, '2027-11-22', 'geçerli bitiş değişmez');
    assert.equal(error.textContent, '');

    start.value = '2027-11-25';
    start.fire('change');
    assert.equal(end.value, '2027-11-25', 'geride kalan bitiş aynı güne çekilir');
});

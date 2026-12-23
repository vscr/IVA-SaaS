'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { runInNewContext } = require('node:vm');

const source = readFileSync(join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/agency-portal.js'), 'utf8');

function element(nodes = {}) {
    const events = new Map();
    return {
        children: [],
        textContent: '',
        dataset: {},
        querySelector(selector) { return nodes[selector]; },
        querySelectorAll(selector) { return this.children.flatMap(child => child.children).filter(child => child.tagName === selector); },
        append(...children) { this.children.push(...children); },
        replaceChildren(...children) { this.children = children; },
        addEventListener(name, listener) { events.set(name, listener); },
        trigger(name, event) { return events.get(name)(event); }
    };
}

function harness(fetch = () => {}) {
    const count = Object.assign(element(), { valueAsNumber: 0, max: '4' });
    const ages = Object.assign(element(), { dataset: { fieldName: 'childAges' } });
    const form = element({ '[data-child-count]': count, '[data-child-ages]': ages });
    form.dataset.maxAge = '6';
    form.elements = { checkIn: { value: '2027-01-01' }, checkOut: { value: '2027-01-03' } };
    form.action = '/Agency/Search';
    const editCount = Object.assign(element(), { valueAsNumber: 2, max: '4' });
    const editAges = Object.assign(element(), { dataset: { fieldName: 'ChildAges' } });
    const editForm = element({ '[data-child-count]': editCount, '[data-child-ages]': editAges });
    editForm.dataset.maxAge = '6';

    const results = element();
    const status = element();
    const section = element({ '[data-search-form]': form, '[data-search-results]': results, '[data-search-status]': status });
    const print = element();
    let printed = 0;
    const document = element({ '[data-agency-search]': section, '[data-agency-print]': print });
    document.querySelectorAll = selector => selector === '[data-edit-form]' ? [editForm] : [];
    document.createElement = tagName => Object.assign(element(), { tagName });
    function FormData(form) { return [
        ['checkIn', form.elements.checkIn.value], ['checkOut', form.elements.checkOut.value],
        ['childCount', String(count.valueAsNumber)], ...ages.querySelectorAll('input').map(input => [input.name, input.value])
    ]; }
    runInNewContext(source, {
        document, window: { print: () => { printed += 1; } }, URLSearchParams, AbortController, FormData, fetch
    });
    return { form, count, ages, editAges, editCount, status, print, printed: () => printed };
}

test('arama ve düzenleme çocuk yaşlarını ayrı alan adlarıyla toplar, var olan yaş korunur', () => {
    const { count, ages, editAges, editCount } = harness();
    assert.equal(editAges.children.length, 0);
    count.valueAsNumber = 1;
    count.trigger('input');
    const [first] = ages.querySelectorAll('input');
    assert.equal(first.name, 'childAges');
    assert.equal(first.max, '6');
    assert.equal(first.required, true);
    first.value = '4';
    count.valueAsNumber = 2;
    count.trigger('input');
    assert.deepEqual(ages.querySelectorAll('input').map(input => input.value), ['4', '']);

    editCount.valueAsNumber = 3;
    editCount.trigger('input');
    assert.deepEqual(editAges.querySelectorAll('input').map(input => input.name), ['ChildAges', 'ChildAges', 'ChildAges']);
});

test('giriş tarihi değişince çıkış tarihi ileri alınır ve eski aramanın cevabı gösterilmez', async () => {
    const calls = [];
    const { form, count, ages, status } = harness((url, options) => new Promise(resolve => calls.push({ url, options, resolve })));
    count.valueAsNumber = 2;
    count.trigger('input');
    ages.querySelectorAll('input').forEach((input, index) => { input.value = String(index + 2); });
    const results = form.trigger('submit', { preventDefault() {} });
    assert.deepEqual(new URL(calls[0].url, 'https://otel.test').searchParams.getAll('childAges'), ['2', '3']);
    form.elements.checkIn.value = '2027-01-06';
    form.trigger('input');
    assert.equal(form.elements.checkOut.value, '2027-01-07');
    assert.equal(calls[0].options.signal.aborted, true);
    calls[0].resolve({ ok: true, headers: new Headers({ 'Content-Type': 'application/json' }), json: async () => ({ rooms: [] }) });
    await results;
    assert.equal(status.textContent, '');
});

test('arama sunucu doğrulama hatasını metin olarak gösterir ve ekstre yazdırma düğmesi tarayıcıyı çağırır', async () => {
    const { form, status, print, printed } = harness(async () => ({
        ok: false, status: 400, headers: new Headers({ 'Content-Type': 'application/json' }),
        json: async () => ({ error: 'Her çocuğun yaşını girin.' })
    }));
    await form.trigger('submit', { preventDefault() {} });
    assert.equal(status.textContent, 'Her çocuğun yaşını girin.');
    print.trigger('click');
    assert.equal(printed(), 1);
});


test('seçenek etiketi pansiyon, plan ve kuruşlu toplamı gösterir', () => {
    const { optionText } = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/agency-portal.js');
    assert.equal(optionText({ label: 'Kahvaltılı · Oda + Kahvaltı', total: 3600 }), 'Kahvaltılı · Oda + Kahvaltı · ₺3.600,00');
    assert.equal(optionText({ label: 'Standart · Sadece Oda', total: 3000.75 }), 'Standart · Sadece Oda · ₺3.000,75');
});

test('seçenek listesinde Standart boş kimliktir, sunulmayan plan Standart olur', () => {
    const module = { exports: {} };
    runInNewContext(source, { module, document: { createElement: tag => ({ tag }) } });
    const select = { replaceChildren(...children) { this.children = children; } };
    const options = [
        { ratePlanId: null, label: 'Standart · Sadece Oda', total: 3000 },
        { ratePlanId: 7, label: 'Kahvaltılı · Oda + Kahvaltı', total: 3600 }
    ];
    module.exports.fillOptions(select, options, '7');
    assert.equal(select.value, '7');
    assert.equal(select.children[0].value, '');
    assert.equal(select.children[1].textContent, 'Kahvaltılı · Oda + Kahvaltı · ₺3.600,00');
    module.exports.fillOptions(select, options, '99');
    assert.equal(select.value, '');
});

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const auto = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/auto-submit.js');

function field(marked, form) {
    return { form, matches: sel => sel === '[data-auto-submit]' && marked };
}

test('data-auto-submit alanı değişince form requestSubmit ile gönderilir (submit olayı tetiklenir)', () => {
    let requested = 0, submitted = 0;
    const form = { requestSubmit() { requested++; }, submit() { submitted++; } };
    assert.equal(auto.autoSubmit(field(true, form)), true);
    assert.equal(requested, 1);
    assert.equal(submitted, 0);
});

test('requestSubmit yoksa eski tarayıcıda form.submit kullanılır', () => {
    let submitted = 0;
    assert.equal(auto.autoSubmit(field(true, { submit() { submitted++; } })), true);
    assert.equal(submitted, 1);
});

test('işaretsiz alan, formsuz alan ya da öğe olmayan hedef göndermez', () => {
    let requested = 0;
    const form = { requestSubmit() { requested++; } };
    assert.equal(auto.autoSubmit(field(false, form)), false);
    assert.equal(auto.autoSubmit(field(true, null)), false);
    assert.equal(auto.autoSubmit(null), false);
    assert.equal(auto.autoSubmit({}), false);
    assert.equal(requested, 0);
});

test('Çeviriler sayfası bölüm seçicisi satır içi onchange taşımaz, auto-submit.js yükler', () => {
    const view = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Admin/Translation/Index.cshtml'), 'utf8');
    assert.doesNotMatch(view, /\son[a-z]+=/);
    assert.match(view, /<select name="section"[^>]*\sdata-auto-submit>/);
    assert.match(view, /<script src="~\/js\/pages\/auto-submit\.js" asp-append-version="true"><\/script>/);
});

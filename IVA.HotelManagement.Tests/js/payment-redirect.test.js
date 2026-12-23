const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { redirect } = require('../../IVA.HotelManagement.Web/wwwroot/js/payment-redirect.js');
const { update, init } = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/platform-payment.js');

test('Redirect form submits once; missing form and blocked navigation keep a usable fallback', () => {
    let calls = 0;
    const form = { dataset: {}, requestSubmit() { calls++; } };
    const doc = { querySelector() { return form; } };
    assert.equal(redirect(doc), true); assert.equal(calls, 1);
    assert.equal(redirect(doc), false); assert.equal(calls, 1);
    assert.equal(redirect({ querySelector: () => null }), false);
    const blocked = { dataset: {}, requestSubmit() { throw new Error('blocked'); } };
    assert.equal(redirect({ querySelector: () => blocked }), false);
    assert.equal(blocked.dataset.submitted, undefined);
});
test('Provider selection and partial refresh hide and disable only inactive credential fields', () => {
    const groups = ['iyzico', 'nestpay'].map(provider => ({
        dataset: { posFields: provider }, inputs: [{ disabled: false }, { disabled: false }],
        querySelectorAll() { return this.inputs; }
    }));
    let selected = 'nestpay';
    const form = { querySelector: () => ({ value: selected }), querySelectorAll: () => groups };
    update(form);
    assert.equal(groups[0].hidden, true); assert.ok(groups[0].inputs.every(i => i.disabled));
    assert.equal(groups[1].hidden, false); assert.ok(groups[1].inputs.every(i => !i.disabled));
    selected = 'iyzico'; init({ querySelector: () => form });
    assert.equal(groups[1].hidden, true); assert.ok(groups[1].inputs.every(i => i.disabled));
    init({ querySelector: () => null });
});
test('Redirect markup has a no-JS submit, no card inputs or inline script, and uses the shared mobile stylesheet', () => {
    const root = path.resolve(__dirname, '../..');
    const partial = fs.readFileSync(path.join(root, 'IVA.HotelManagement.Web/Views/Payment/_CheckoutRedirect.cshtml'), 'utf8');
    assert.match(partial, /type="submit"/); assert.match(partial, /asp-antiforgery="false"/);
    assert.doesNotMatch(partial, /<script|style=|onload=|name="(?:pan|cvv|cardNumber)"/i);
    const checkout = fs.readFileSync(path.join(root, 'IVA.HotelManagement.Web/Views/Payment/Checkout.cshtml'), 'utf8');
    assert.match(checkout, /_CheckoutRedirect/); assert.match(checkout, /payment-redirect.js/);
    const layout = fs.readFileSync(path.join(root, 'IVA.HotelManagement.Web/Views/Shared/_Layout.cshtml'), 'utf8');
    assert.match(layout, /~\/css\/mobile-no-zoom.css/);
});

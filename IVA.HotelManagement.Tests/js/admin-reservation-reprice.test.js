const test = require('node:test');
const assert = require('node:assert/strict');
const r = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-reservation-reprice.js');
const quote = { success: true, eligible: true, totalPrice: 672.5, currentTotal: 1000,
    paidAmount: 700, roomPrice: 504, childFee: 69, extrasTotal: 99.5, ratePlanName: 'Esnek', available: true };
test('öneri ve yalnız pozitif tutarlı döküm N2/tr-TR; metin saf fonksiyonlardan gelir', () => {
    assert.equal(r.suggestionLine(quote), 'Yeni fiyat önerisi: ₺672,50 (şu an ₺1.000,00)');
    assert.equal(r.breakdown(quote), 'Oda ₺504,00 · Çocuk ücreti ₺69,00 · Ek hizmetler ₺99,50 · Plan: Esnek');
    assert.equal(r.breakdown({ roomPrice: 0, childFee: 0, extrasTotal: 0, ratePlanName: 'Standart' }), 'Plan: Standart');
});
test('ödenen tutar yeni toplamı aşarsa mevcut kayıt kuralı için uyarı; eşitse görünmez', () => {
    assert.equal(r.creditLine(quote), "Yeni toplam alınan ödemenin (₺700,00) altında. Kaydetmeden önce rezervasyon detayındaki Tahsilatlar'dan geri alın ya da iade yapın.");
    assert.equal(r.creditLine({ ...quote, paidAmount: 672.5 }), '');
});
test('çakışma ve takvim kapanışı yeni formun açıklaması ve kısa tarihleriyle gösterilir', () => {
    assert.equal(r.conflictLine(quote), '');
    assert.match(r.conflictLine({ available: false, conflicts: [{ checkIn: '2026-11-28', checkOut: '2026-12-02' }] }), /Çakışan rezervasyon kaydedilemez\. · 28 Kas–2 Ara$/);
    assert.match(r.conflictLine({ available: false, conflicts: [] }), /Panelden yine de kaydedilebilir/);
});
function harness() {
    let state = { roomId: '1', checkIn: '2026-11-24', checkOut: '2026-11-26', guestCount: '2', childCount: '1',
        childAges: ['9'], currency: 'TL', status: '1' };
    let pending, delay, calls = 0, view = null, applied = 0;
    const input = { value: '1000' };
    const engine = r.createRepricer({ read: () => state,
        schedule: (fn, ms) => { pending = fn; delay = ms; return fn; }, cancel: () => { pending = null; },
        request: async () => { calls++; return quote; },
        render: (data, used) => { view = { data, used }; },
        apply: data => { applied++; r.applyPrice(input, data); } });
    return { engine, input, set: values => { state = { ...state, ...values }; engine.changed(); },
        run: () => pending?.(), get view() { return view; }, get calls() { return calls; },
        get applied() { return applied; }, get delay() { return delay; } };
}
test('400ms debounce son değişimi ister; kendiliğinden fiyat yazmaz; Uygula sayı alanına yazar', async () => {
    const h = harness();
    h.set({ guestCount: '3' }); h.set({ checkOut: '2026-11-27' });
    assert.equal(h.delay, 400); assert.equal(h.calls, 0); assert.equal(h.input.value, '1000');
    await h.run(); assert.equal(h.calls, 1); assert.equal(h.input.value, '1000');
    assert.equal(h.engine.apply(), true); assert.equal(h.input.value, '672.50');
    assert.equal(h.view.used, true); assert.equal(h.applied, 1);
    h.engine.edited(); assert.equal(h.view.used, false); assert.equal(h.calls, 1);
});
test('ilk oda/tarih/yetişkin/çocuk yaşlarına dönüş kutuyu gizler ve eski Uygula engellenir', async () => {
    const h = harness(); h.set({ childAges: ['10'] }); await h.run();
    h.set({ childAges: ['9'] }); assert.equal(h.view.data, null); assert.equal(h.engine.apply(), false);
    assert.equal(h.input.value, '1000');
});
test('istek sürerken değişim, geri dönüş ve sıra dışı yanıt eski öneriyi uygulayamaz', async () => {
    let state = { roomId: '1', checkIn: '2026-11-24', checkOut: '2026-11-26', guestCount: '2', childCount: '0',
        childAges: [], currency: 'TL', status: '1' };
    let pending, finish, view;
    const engine = r.createRepricer({ read: () => state, schedule: fn => { pending = fn; }, cancel: () => {},
        request: () => new Promise(resolve => { finish = resolve; }), render: data => { view = data; },
        apply: () => assert.fail('stale apply') });
    state = { ...state, guestCount: '3' }; engine.changed(); const run = pending();
    state = { ...state, guestCount: '2' }; engine.changed();
    finish(quote); await run; assert.equal(view, null); assert.equal(engine.apply(), false);
});
test('neden yanıtları tutar ve Uygula üretmez; döviz ve eksik çocuk yaşı istek yapmaz', async () => {
    const h = harness(); h.set({ checkOut: '2026-11-27', currency: 'USD' });
    assert.equal(h.view.data.reason, 'Fiyat önerisi TL tarifesidir; döviz dönüşümü yapılmaz. Tutarı seçilen para biriminde elle girin.');
    assert.equal(h.engine.apply(), false); assert.equal(h.calls, 0);
    h.set({ currency: 'TL', childAges: [''] }); assert.match(h.view.data.reason, /yaşlarını tamamlayın/);
    h.set({ childAges: ['9'], status: '4' }); assert.equal(h.view.data, null);
    h.set({ status: '3' }); assert.equal(h.view.data, null);
});
test('kanal/acente/silinmiş plan nedenleri sunucu metniyle gösterilir; Uygula kapalıdır', async () => {
    for (const reason of ['Kanal rezervasyonu; fiyat kanaldan gelir.',
        'Acente rezervasyonu; fiyat acente anlaşmasından gelir.', 'Fiyat planı artık sunulmuyor; tutarı elle girin.']) {
        let task, view;
        const state = { roomId: 1, childCount: 0, childAges: [], currency: 'TL' };
        const engine = r.createRepricer({ read: () => state, schedule: fn => { task = fn; }, cancel: () => {},
            request: async () => ({ success: true, eligible: false, reason }), render: data => { view = data; },
            apply: () => assert.fail('ineligible apply') });
        state.roomId = 2; engine.changed(); await task();
        assert.equal(view.reason, reason); assert.equal(engine.apply(), false);
    }
});

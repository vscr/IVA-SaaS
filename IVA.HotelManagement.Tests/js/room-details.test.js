// node --test IVA.HotelManagement.Tests/js/room-details.test.js
// Oda sayfasının tek rezervasyon kutusu (docs/GUEST_ROOM_CARDS.md §6): "Rezervasyona geç" sihirbaza oda, tarih, kişi,
// çocuk ve (hepsi seçiliyse) yaşları taşır; tutar /Room/StayQuote'a kutunun kişi seçimiyle sorulur, çocuk yaşı eksikse
// sorulmaz; toplam satırı sunucunun tutarını yazar; alt çubuk yalnız düğme ekranın üstünden çıkınca. Üretim betiği
// sayfasız yüklenir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/room-details.js'), 'utf8');

function load() {
    const context = { window: {}, Math, String, Array, Object, Number, encodeURIComponent, isNaN };
    vm.runInNewContext(source, context);
    return context.window.RoomBooking;
}

const base = '/Reservation/Create?roomId=7';

test('sihirbaz adresi: oda + tarihler + kişi + çocuk + yaşlar (sihirbazın okuduğu parametreler)', () => {
    const B = load();
    assert.equal(B.href(base, { checkIn: '2026-12-01', checkOut: '2026-12-03', adults: 2, children: 0, childAges: [] }),
        '/Reservation/Create?roomId=7&checkIn=2026-12-01&checkOut=2026-12-03&guests=2');
    assert.equal(B.href(base, { checkIn: '2026-12-01', checkOut: '2026-12-03', adults: 2, children: 2, childAges: [5, 1] }),
        '/Reservation/Create?roomId=7&checkIn=2026-12-01&checkOut=2026-12-03&guests=2&children=2&childAges=5,1');
    // Yaş eksikse yaşlar taşınmaz (sihirbaz sorar); tarih yoksa yalnız kişi.
    assert.equal(B.href(base, { checkIn: '2026-12-01', checkOut: '2026-12-03', adults: 3, children: 2, childAges: [5, ''] }),
        '/Reservation/Create?roomId=7&checkIn=2026-12-01&checkOut=2026-12-03&guests=3&children=2');
    assert.equal(B.href(base, { checkIn: null, checkOut: null, adults: 2, children: 0, childAges: [] }), base + '&guests=2');
    assert.equal(B.href('/en/Reservation/Create', { adults: 1, children: 0 }), '/en/Reservation/Create?guests=1');
});

test('StayQuote sorgusu kutunun seçimiyle; tarih ya da çocuk yaşı eksikse sorulmaz', () => {
    const B = load();
    assert.equal(B.quoteQuery(7, { checkIn: '2026-12-01', checkOut: '2026-12-03', adults: 2, children: 0, childAges: [] }),
        '?roomId=7&checkIn=2026-12-01&checkOut=2026-12-03&guests=2');
    assert.equal(B.quoteQuery(7, { checkIn: '2026-12-01', checkOut: '2026-12-03', adults: 2, children: 2, childAges: [5, 1] }),
        '?roomId=7&checkIn=2026-12-01&checkOut=2026-12-03&guests=2&children=2&childAges=5%2C1');
    assert.equal(B.quoteQuery(7, { checkIn: '2026-12-01', checkOut: '2026-12-03', adults: 2, children: 1, childAges: [''] }), null);
    assert.equal(B.quoteQuery(7, { checkIn: null, checkOut: null, adults: 2, children: 0, childAges: [] }), null);
    assert.equal(B.agesComplete({ children: 0 }), true);
    assert.equal(B.agesComplete({ children: 2, childAges: [0, 11] }), true, '0 yaş geçerli');
    assert.equal(B.agesComplete({ children: 2, childAges: [4] }), false);
});

test('toplam satırı sunucunun tutarını şablona yazar; çocuk varsa ayrı şablon', () => {
    const B = load();
    const S = { stayTotal: '{0} yetişkin için toplam {1}', stayTotalChildren: '{0} yetişkin + {1} çocuk için toplam {2}' };
    assert.equal(B.totalText(S, 2, 0, '₺3.000'), '2 yetişkin için toplam ₺3.000');
    assert.equal(B.totalText(S, 2, 1, '₺3.500'), '2 yetişkin + 1 çocuk için toplam ₺3.500');
    // Tutar hesaplanmaz: betikte fiyat çarpımı yok, toplam StayQuote yanıtından okunur.
    assert.match(source, /formatMoney\(data\.total\)/);
    assert.equal(/price\s*\*|\*\s*nights/.test(source), false);
});

test('alt çubuk: kutunun düğmesi ekranın üstünden çıkınca görünür, henüz gelinmemişken değil', () => {
    const B = load();
    assert.equal(B.barVisible({ top: -120, bottom: -60 }), true);
    assert.equal(B.barVisible({ top: 900, bottom: 950 }), false);
    assert.equal(B.barVisible({ top: 100, bottom: 150 }), false);
    assert.equal(B.barVisible(null), false);
    assert.equal(B.clamp(5, 1, 4), 4);
    assert.equal(B.clamp(0, 1, 4), 1);
});

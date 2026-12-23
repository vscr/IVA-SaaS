// node --test IVA.HotelManagement.Tests/js/reservation-wizard-room-dialog.test.js
// Misafir sihirbazı oda penceresi (15.11.2026): "Bu odayı seç" listedeki seçimle AYNI kuraldan geçer (addRoom → planAdd),
// düğme seçili/seçilemez durumu listeyle tutarlıdır, tutar /Room/StayQuote'a sihirbazın bu odaya yazacağı kişi/çocuk/yaş
// ve planla sorulur; galeri oda sayfasıyla ortak modülden (room-gallery.js). Üretim betiği sayfasız yüklenir.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/reservation-wizard.js'), 'utf8');

function load() {
    const context = { window: {}, Date, Math, Number, String, Object, Array, encodeURIComponent, parseInt };
    vm.runInNewContext(source, context);
    return context.window.ReservationWizardRooms;
}

const card = (id, capacity, maxChildren) => ({ id, name: 'Bungalov ' + id, capacity, maxChildren });
const plain = value => JSON.parse(JSON.stringify(value));

test('tek oda (ana durum): bütün kişiler odaya yazılır, plan numarası saklanır', () => {
    const R = load();
    const res = R.planAdd(card(7, 4, 2), [], { plan: '', limit: 3, adults: 2, children: 1 });
    assert.equal(res.refusal, '');
    assert.deepEqual(plain(res.rooms), [{ id: 7, name: 'Bungalov 7', capacity: 4, maxChildren: 2, ratePlanId: null, guestCount: 2, childCount: 1 }]);
    assert.equal(R.planAdd(card(7, 4, 2), [], { plan: '12', limit: 3, adults: 2, children: 0 }).entry.ratePlanId, 12);
});

test('çok oda: kalan kişiler yeni odaya, kapasite ve çocuk sınırıyla', () => {
    const R = load();
    const first = R.planAdd(card(1, 2, 0), [], { plan: '', limit: 3, adults: 5, children: 2 }).rooms;
    assert.deepEqual(plain(first).map(r => [r.guestCount, r.childCount]), [[2, 0]]);
    const second = R.planAdd(card(2, 4, 2), first, { plan: '', limit: 3, adults: 5, children: 2 });
    assert.equal(second.refusal, '');
    assert.deepEqual(plain(second.rooms).map(r => [r.id, r.guestCount, r.childCount]), [[1, 2, 0], [2, 3, 2]]);
});

test('kalan yetişkin yoksa en kalabalık odadan bir yetişkin alınır; girdiler değiştirilmez', () => {
    const R = load();
    const rooms = [{ id: 1, name: 'A', capacity: 4, maxChildren: 0, ratePlanId: null, guestCount: 3, childCount: 0 }];
    const before = plain(rooms);
    const res = R.planAdd(card(2, 2, 0), rooms, { plan: '', limit: 3, adults: 3, children: 0 });
    assert.equal(res.refusal, '');
    assert.deepEqual(plain(res.rooms).map(r => r.guestCount), [2, 1]);
    assert.deepEqual(plain(rooms), before, 'pencere önizlemesi gerçek seçimi değiştirmemeli');
});

test('eklenemeyen oda: oda sınırı ya da her odaya bir yetişkin kalmıyor', () => {
    const R = load();
    const one = [{ id: 1, name: 'A', capacity: 2, maxChildren: 0, ratePlanId: null, guestCount: 1, childCount: 0 }];
    assert.equal(R.planAdd(card(2, 2, 0), one, { plan: '', limit: 3, adults: 1, children: 0 }).refusal, 'noMoreAdults');
    assert.equal(R.planAdd(card(2, 2, 0), one, { plan: '', limit: 1, adults: 4, children: 0 }).refusal, 'tooManyRooms');
    assert.deepEqual(plain(R.planAdd(card(2, 2, 0), one, { plan: '', limit: 1, adults: 4, children: 0 }).rooms), plain(one));
});

test('pencere düğmesi: seçilebilir, seçili (çıkarılabilir), kalış kuralına takılan, eklenemeyen', () => {
    const R = load();
    assert.deepEqual(plain(R.dialogAction({ ruleNote: '', selected: false, refusal: '' })),
        { mode: 'select', pressed: false, disabled: false, removable: false, note: '' });
    assert.deepEqual(plain(R.dialogAction({ ruleNote: '', selected: true, refusal: '' })),
        { mode: 'selected', pressed: true, disabled: false, removable: true, note: '' });
    const blocked = R.dialogAction({ ruleNote: 'En az 3 gece', selected: false, refusal: '' });
    assert.equal(blocked.mode, 'blocked');
    assert.equal(blocked.note, 'En az 3 gece');
    assert.equal(blocked.disabled, true);
    const refused = R.dialogAction({ ruleNote: '', selected: false, refusal: 'En fazla 3 oda' });
    assert.equal(refused.mode, 'refused');
    assert.equal(refused.disabled, true);
    assert.equal(refused.note, 'En fazla 3 oda');
    // Seçili oda kalış kuralından önce gelmez: kural notu varsa oda seçilemez (liste de aynı).
    assert.equal(R.dialogAction({ ruleNote: 'Kapalı', selected: true, refusal: '' }).mode, 'blocked');
});

test('çocuk yaşları odalara seçim sırasıyla düşer (sunucudaki SplitAges); eksikse null', () => {
    const R = load();
    const rooms = [{ childCount: 1 }, { childCount: 0 }, { childCount: 2 }];
    assert.deepEqual(plain(R.childAgesFor(rooms, 0, [3, 8, 11])), [3]);
    assert.deepEqual(plain(R.childAgesFor(rooms, 1, [3, 8, 11])), []);
    assert.deepEqual(plain(R.childAgesFor(rooms, 2, [3, 8, 11])), [8, 11]);
    assert.equal(R.childAgesFor(rooms, 2, [3, 8]), null);
});

test('StayQuote sorgusu sihirbazın kişi, çocuk, yaş ve planını taşır', () => {
    const R = load();
    assert.equal(R.stayQuoteQuery({ roomId: 5, checkIn: '2026-11-18', checkOut: '2026-11-20', guests: 2, children: 0, childAges: [], ratePlanId: '' }),
        '?roomId=5&checkIn=2026-11-18&checkOut=2026-11-20&guests=2');
    assert.equal(R.stayQuoteQuery({ roomId: 5, checkIn: '2026-11-18', checkOut: '2026-11-20', guests: 2, children: 2, childAges: [3, 8], ratePlanId: '4' }),
        '?roomId=5&checkIn=2026-11-18&checkOut=2026-11-20&guests=2&children=2&childAges=3%2C8&ratePlanId=4');
    // Grupta koşul grubun toplam yetişkiniyle seçilir; tek odada (ya da eşitse) gönderilmez.
    assert.equal(R.stayQuoteQuery({ roomId: 6, checkIn: '2026-11-18', checkOut: '2026-11-20', guests: 1, children: 0, childAges: [], ratePlanId: '', policyGuests: 5 }),
        '?roomId=6&checkIn=2026-11-18&checkOut=2026-11-20&guests=1&policyGuests=5');
    assert.equal(R.stayQuoteQuery({ roomId: 6, checkIn: '2026-11-18', checkOut: '2026-11-20', guests: 2, children: 0, childAges: [], ratePlanId: '', policyGuests: 2 }),
        '?roomId=6&checkIn=2026-11-18&checkOut=2026-11-20&guests=2');
    // Yaşlar eksikse çocuk gönderilmez (sunucu yaşsız çocuğu reddeder; pencere boş kalmaz).
    assert.equal(R.stayQuoteQuery({ roomId: 5, checkIn: '2026-11-18', checkOut: '2026-11-20', guests: 2, children: 2, childAges: null, ratePlanId: '' }),
        '?roomId=5&checkIn=2026-11-18&checkOut=2026-11-20&guests=2');
});

// Galeri kuralları (sonda başa dönme, "1 / N", kaydırma, ok tuşları, tam ekran) oda sayfasıyla ortak modülde:
// wwwroot/js/room-gallery.js (room-gallery.test.js). Pencere kendi galeri kodunu taşımaz, aynı modülü kullanır.
test('oda penceresi galeriyi ortak modülden çizer ve bağlar (oda sayfasıyla aynı)', () => {
    assert.match(source, /Gallery\.markup\(images, galleryStrings\(\)/);
    assert.match(source, /Gallery\.mount\(root, roomDialogState\.images, \{ strings: galleryStrings\(\), keyScope: els\.roomDialog/);
    assert.match(source, /var Gallery = window\.RoomGallery;/);
    // Eski kopya kalmadı: kendi indeks/kaydırma/ok tuşu kuralı ve rw-gallery işaretlemesi yok.
    for (const gone of ['galleryIndex', 'galleryPosition', 'swipeStep', 'keyStep', 'rw-gallery', 'showGalleryImage', 'stepGallery'])
        assert.equal(source.includes(gone), false, gone + ' sihirbazda kalmamalı');
    const R = load();
    assert.equal(R.galleryIndex, undefined);

    // Sihirbaz sayfası modülü sihirbaz betiğinden ÖNCE yükler; stil de ortak.
    const view = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Reservation/CreateWizard.cshtml'), 'utf8');
    const gallery = view.indexOf('~/js/room-gallery.js'), wizard = view.indexOf('~/js/pages/reservation-wizard.js');
    assert.ok(gallery > 0 && gallery < wizard, 'room-gallery.js, reservation-wizard.js betiğinden önce yüklenmeli');
    assert.ok(view.includes('~/css/room-gallery.css'));
    for (const key of ['galleryOpen', 'galleryClose', 'galleryViewer']) assert.ok(view.includes('["' + key + '"]'), key);
});

test('oda sayfası da aynı modülü ve aynı işaretleme sözleşmesini kullanır', () => {
    const page = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Room/Details.cshtml'), 'utf8');
    const gallery = page.indexOf('~/js/room-gallery.js'), details = page.indexOf('~/js/pages/room-details.js');
    assert.ok(gallery > 0 && gallery < details);
    for (const attr of ['data-rg ', 'data-rg-stage', 'data-rg-open', 'data-rg-main', 'data-rg-step="-1"', 'data-rg-step="1"', 'data-rg-pos', 'data-rg-thumb'])
        assert.ok(page.includes(attr), attr);
    const details_js = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/room-details.js'), 'utf8');
    assert.match(details_js, /window\.RoomGallery\.mount\(root, gal\.items/);
    for (const gone of ['openLightbox', 'galleryPrev', 'galleryNext', 'lightbox']) assert.equal(details_js.includes(gone), false, gone);
});

test('koşulun ilk satırı alt çubukta özet olarak', () => {
    const R = load();
    assert.equal(R.firstLine('Genel koşullar: 11 Kasım 2026 tarihine kadar ücretsiz iptal.\nÖn ödeme: 1 gece'), 'Genel koşullar: 11 Kasım 2026 tarihine kadar ücretsiz iptal.');
    assert.equal(R.firstLine('\n  \nTek satır'), 'Tek satır');
    assert.equal(R.firstLine(null), '');
});

test('görünür sonuçlar yalnız sunucunun oda gruplarını kullanır', () => {
    const R = load();
    const cards = [card(3, 4, 0), card(2, 2, 0), card(1, 2, 0), card(4, 4, 0)];
    const groups = [{ name: 'Deniz', ids: [1, 2] }, { name: 'Bahçe', ids: [3, 5] }];
    const visible = R.groupCards(cards, groups);
    assert.deepEqual(plain(visible).map(g => [g.name, g.members.map(r => r.id)]),
        [['Bungalov 3', [3]], ['Deniz', [1, 2]], ['Bungalov 4', [4]]]);
});

test('tip adedi ilk müsait odayı seçer; ekleme ve çıkarma mevcut atamayı korur', () => {
    const R = load();
    const cards = [card(1, 3, 1), card(2, 3, 1), card(3, 3, 1)];
    cards[0].bookingName = 'Oda 101';
    const opts = { plan: '6', limit: 3, adults: 3, children: 1 };
    const one = R.planQuantity(cards, [], 1, opts);
    assert.deepEqual(plain(one.rooms).map(r => [r.id, r.name, r.ratePlanId]), [[1, 'Oda 101', 6]]);
    const two = R.planQuantity(cards, one.rooms, 2, opts);
    assert.deepEqual(plain(two.rooms).map(r => [r.id, r.guestCount, r.childCount]), [[1, 2, 1], [2, 1, 0]]);
    assert.deepEqual(plain(R.planQuantity(cards, two.rooms, 1, opts).rooms).map(r => r.id), [1]);
    assert.deepEqual(plain(R.planQuantity(cards, two.rooms, 0, opts).rooms), []);
    assert.equal(one.rooms[0].guestCount, 3, 'mevcut seçim mutasyona uğramaz');
});

test('adet ekleme yarıda reddedilirse eski seçim bütünüyle korunur', () => {
    const R = load();
    const cards = [card(1, 2, 0), card(2, 2, 0), card(3, 2, 0)];
    const rooms = [];
    assert.equal(R.planQuantity(cards, rooms, 3, { limit: 2, adults: 3 }).refusal, 'tooManyRooms');
    const refused = R.planQuantity(cards, rooms, 3, { limit: 3, adults: 2 });
    assert.equal(refused.refusal, 'noMoreAdults');
    assert.equal(refused.rooms, rooms);
});

// H1 (24.11.2026, fiyat uçtan uca testi): tip kartında "TEST - İade edilmez %7" seçiliyken "Detayları Gör" pencereyi
// Standart'a döndürüyordu (6.203 ₺ yerine 6.670 ₺, "ücretsiz iptal"). Pencere kartta işaretli planı kullanır.
test('oda penceresi kartta seçili fiyat seçeneğini kullanır (seçili oda > kart > filtre > Standart)', () => {
    const R = load();
    // Oda seçili değil, tip kartında iade edilmez plan (15) işaretli: pencere 15 ile sorar ve 15 ile seçer.
    assert.equal(R.dialogPlan({ selected: null, hasPlans: true, card: '15', filter: null }), '15');
    // Kartta Standart seçiliyse filtre ne olursa olsun Standart.
    assert.equal(R.dialogPlan({ selected: null, hasPlans: true, card: '', filter: '16' }), '');
    // Oda seçiliyse odanın kendi planı (kart listesi başka bir seçenekte kalmış olsa da).
    assert.equal(R.dialogPlan({ selected: '16', hasPlans: true, card: '15', filter: null }), '16');
    assert.equal(R.dialogPlan({ selected: '', hasPlans: true, card: '15', filter: null }), '');
    // Kartta plan denetimi yoksa plan filtresi, o da yoksa Standart; plansız otelde hep Standart.
    assert.equal(R.dialogPlan({ selected: null, hasPlans: true, card: null, filter: '16' }), '16');
    assert.equal(R.dialogPlan({ selected: null, hasPlans: true, card: null, filter: null }), '');
    assert.equal(R.dialogPlan({ selected: null, hasPlans: false, card: '15', filter: '16' }), '');

    // Seçilen plan StayQuote'a geçer (tutar ve koşul sunucunun QuoteAsync hesabından).
    const plan = R.dialogPlan({ selected: null, hasPlans: true, card: '15', filter: null });
    assert.match(R.stayQuoteQuery({ roomId: 2, checkIn: '2027-02-15', checkOut: '2027-02-17', guests: 2, children: 0, childAges: [], ratePlanId: plan }),
        /&ratePlanId=15$/);
});

test('oda penceresi planı tek kaynaktan alır: tutar, pansiyon ve "Bu odayı seç" aynı dialogPlan', () => {
    // Pencere planı kartın "Fiyat seçeneği" listesinden okur; seçim düğmesi ve pansiyon satırı aynı yardımcıdan geçer.
    assert.match(source, /function dialogPlan\(r\) \{[\s\S]*?Rooms\.dialogPlan\(\{ selected: sel \? planValue\(sel\) : null, hasPlans: hasPlans\(\), card: cardPlanChoice\(r\.id\)/);
    assert.match(source, /function cardPlanChoice\(id\) \{[\s\S]*?querySelector\('\[data-group-plan\]'\)/);
    assert.match(source, /addRoom\(r\.id, dialogPlan\(r\), \{ quiet: true \}\)/);
    assert.match(source, /var plan = dialogPlan\(r\);[\s\S]*?loadStayQuote\(r, planned, plan\)/);
    assert.match(source, /var value = dialogPlan\(card\);/);
    // Planın "dahil" notu pencerede de görünür.
    assert.match(source, /data-rd-plan-note/);
});

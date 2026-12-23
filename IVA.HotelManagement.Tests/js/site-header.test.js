// node --test IVA.HotelManagement.Tests/js/site-header.test.js
// Misafir sitesi üst menüsü (docs/GUEST_HEADER_EFFECTS.md §2): aşağı kaydırınca gizlenme / yukarıda geri gelme eşiği,
// açılır menünün ekrandan taşınca öbür kenara açılması (RTL dahil), ok tuşlarıyla gezinme ve telefon katmanında odak
// tuzağı. Üretim betiği (site.js) sayfasız yüklenir; DOM bağlantıları sahte belgeyle atlanır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/site.js'), 'utf8');

function load() {
    const document = {
        querySelectorAll: () => [], querySelector: () => null, getElementById: () => null,
        addEventListener() {}, currentScript: null, documentElement: { dir: 'ltr' }
    };
    const window = { addEventListener() {}, location: { hash: '' }, scrollY: 0 };
    const context = { window, document, Math, setTimeout, clearTimeout, Promise };
    vm.runInNewContext(source, context);
    return context.window.IvaHeader;
}

const plain = value => JSON.parse(JSON.stringify(value));

function scroll(H, positions, locked) {
    let state = { anchor: 0, hidden: false };
    return positions.map(y => (state = H.next(state, y, locked && locked(y))));
}

test('10 px\'ten sonra dolu zemin; sayfanın başında menü hiç gizlenmez', () => {
    const H = load();
    assert.equal(H.SCROLLED_AT, 10);
    assert.deepEqual(plain(H.next({ anchor: 0, hidden: false }, 10, false)), { anchor: 10, hidden: false, scrolled: false });
    assert.deepEqual(plain(H.next({ anchor: 0, hidden: false }, 11, false)), { anchor: 11, hidden: false, scrolled: true });
    // HIDE_AFTER'a kadar aşağı inmek de gizlemez.
    const states = scroll(H, [40, 80, 120, H.HIDE_AFTER]);
    assert.ok(states.every(s => !s.hidden));
    // Negatif (iOS esneme) konum sıfır sayılır.
    assert.deepEqual(plain(H.next({ anchor: 0, hidden: false }, -30, false)), { anchor: 0, hidden: false, scrolled: false });
});

test('aşağı kaydırınca gizlenir, yukarı kaydırınca geri gelir; küçük titreşim yön değiştirmez', () => {
    const H = load();
    const [, down, jitterUp, up, downAgain] = scroll(H, [200, 400, 397, 380, 420]);
    assert.equal(down.hidden, true);
    assert.equal(jitterUp.hidden, true, '3 px geri titreşim menüyü göstermemeli');
    assert.equal(jitterUp.anchor, 400);
    assert.equal(up.hidden, false);
    assert.equal(downAgain.hidden, true);
    // Adım adım küçük kaydırmalar birikerek eşiği aşar.
    const small = scroll(H, [300, 302, 304, 306, 308]);
    assert.equal(small[small.length - 1].hidden, true);
    // Yukarı dönüp HIDE_AFTER altına inince her durumda görünür.
    assert.equal(H.next({ anchor: 900, hidden: true }, 100, false).hidden, false);
});

test('odak menüdeyken, açılır menü ya da katman açıkken menü gizlenmez', () => {
    const H = load();
    const states = scroll(H, [300, 600, 900], () => true);
    assert.ok(states.every(s => !s.hidden && s.scrolled));
    // Kilit kalkınca yeni çapadan devam eder (hemen gizlenmez).
    const after = H.next(states[2], 902, false);
    assert.equal(after.hidden, false);
});

test('açılır menü ekrandan taşacaksa öbür kenara açılır; RTL\'de sol kenar', () => {
    const H = load();
    assert.equal(H.shouldFlip({ left: 900, right: 1100 }, 1280, false), false);
    assert.equal(H.shouldFlip({ left: 1100, right: 1300 }, 1280, false), true);
    assert.equal(H.shouldFlip({ left: 1080, right: 1276 }, 1280, false), true, '8 px kenar payı');
    assert.equal(H.shouldFlip({ left: 20, right: 220 }, 1280, true), false);
    assert.equal(H.shouldFlip({ left: -40, right: 160 }, 1280, true), true);
});

test('Keşfet menüsünde ok tuşları sarar, Home/End uçlara gider; başka tuş müdahale etmez', () => {
    const H = load();
    assert.equal(H.moveIndex(-1, 'ArrowDown', 4), 0);
    assert.equal(H.moveIndex(-1, 'ArrowUp', 4), 3);
    assert.equal(H.moveIndex(3, 'ArrowDown', 4), 0);
    assert.equal(H.moveIndex(0, 'ArrowUp', 4), 3);
    assert.equal(H.moveIndex(1, 'ArrowDown', 4), 2);
    assert.equal(H.moveIndex(2, 'Home', 4), 0);
    assert.equal(H.moveIndex(0, 'End', 4), 3);
    assert.equal(H.moveIndex(1, 'Tab', 4), -1);
    assert.equal(H.moveIndex(0, 'ArrowDown', 0), -1);
});

test('telefon katmanında Tab sondan başa, Shift+Tab baştan sona sarar', () => {
    const H = load();
    assert.equal(H.trapIndex(5, 6, false), 0);
    assert.equal(H.trapIndex(0, 6, true), 5);
    assert.equal(H.trapIndex(2, 6, false), -1, 'aradaki öğelerde tarayıcı sırası');
    assert.equal(H.trapIndex(2, 6, true), -1);
    assert.equal(H.trapIndex(-1, 6, false), 0, 'odak katman dışındaysa içeri döner');
    assert.equal(H.trapIndex(-1, 6, true), 5);
    assert.equal(H.trapIndex(0, 0, false), -1);
});

test('tanıtım şeridi: menü şeridin altından başlar, kaydırınca yukarı oturur; şerit yoksa hep 0', () => {
    const H = load();
    assert.equal(H.headerTop(36, 0), 36);
    assert.equal(H.headerTop(36, 10), 26);
    assert.equal(H.headerTop(36, 36), 0);
    assert.equal(H.headerTop(36, 400), 0);
    assert.equal(H.headerTop(36, -20), 36, 'iOS esnemesi (negatif konum) şeridin altında tutar');
    assert.equal(H.headerTop(35.6, 0.4), 36, 'yarım pikseller yuvarlanır');
    assert.equal(H.headerTop(0, 0), 0);
    assert.equal(H.headerTop(undefined, 50), 0);
    // Menü gizlenmeye başladığında (HIDE_AFTER) şerit çoktan ekrandan çıkmıştır.
    assert.equal(H.headerTop(64, H.HIDE_AFTER), 0);
});

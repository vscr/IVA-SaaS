// node --test IVA.HotelManagement.Tests/js/site-effects.test.js
// Misafir sitesi efektleri (docs/GUEST_HEADER_EFFECTS.md §3): belirme yalnız IntersectionObserver varken ve "hareketi
// azalt" kapalıyken, yalnız ilk ekranın altındaki öğe gizlenir, aynı anda görünenler 80 ms arayla; parallax en çok %15
// ve telefonda / hareketi azalt'ta kapalı; yukarı çık 600 px'ten sonra. Üretim betiği sahte belgeyle yüklenir ve
// reveal sınıflarının gerçekten yalnız ekranın altındakilere verildiği sınanır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/site-effects.js'), 'utf8');

function classList() {
    const set = new Set();
    return {
        add: (...n) => n.forEach(x => set.add(x)), remove: (...n) => n.forEach(x => set.delete(x)),
        contains: n => set.has(n), toggle: (n, on) => (on ? set.add(n) : set.delete(n)), values: () => [...set]
    };
}

function element(top, reveal) {
    const attrs = reveal ? { 'data-reveal': reveal } : {};
    return {
        classList: classList(), style: { setProperty() {}, removeProperty() {} }, children: [],
        hasAttribute: n => n in attrs, setAttribute: (n, v) => { attrs[n] = v; },
        getBoundingClientRect: () => ({ top })
    };
}

function load({ reducedMotion = false, io = true, items = [] } = {}) {
    const html = { classList: classList(), clientHeight: 800, scrollHeight: 3000 };
    const observed = [];
    const document = {
        documentElement: html,
        querySelectorAll: sel => (sel === '[data-reveal]' ? items : []),
        querySelector: () => null, getElementById: () => null
    };
    const window = {
        innerHeight: 800, scrollY: 0, addEventListener() {},
        matchMedia: q => ({ matches: q.includes('reduce') ? reducedMotion : false }),
        requestAnimationFrame: cb => cb()
    };
    if (io) window.IntersectionObserver = function () { return { observe: el => observed.push(el), unobserve() {} }; };
    const context = { window, document, Math, String, Array, setTimeout, clearTimeout };
    context.IntersectionObserver = window.IntersectionObserver;
    vm.runInNewContext(source, context);
    return { E: context.window.IvaEffects, html, observed };
}

test('belirme: yalnız ilk ekranın altındakiler gizlenir, html.js-reveal yalnız o zaman eklenir', () => {
    const above = element(-400, 'up'), inView = element(300, 'up'), below = element(1200, 'up'), farBelow = element(2400, 'left');
    const { html, observed } = load({ items: [above, inView, below, farBelow] });
    assert.ok(html.classList.contains('js-reveal'));
    assert.equal(above.classList.contains('reveal-pending'), false);
    assert.equal(inView.classList.contains('reveal-pending'), false, 'ilk ekrandaki içerik hiç gizlenmez');
    assert.equal(below.classList.contains('reveal-pending'), true);
    assert.equal(farBelow.classList.contains('reveal-pending'), true);
    assert.deepEqual(observed, [below, farBelow]);
});

test('"hareketi azalt" ya da IntersectionObserver yoksa hiçbir şey gizlenmez', () => {
    for (const options of [{ reducedMotion: true }, { io: false }]) {
        const below = element(1500, 'up');
        const { html, observed } = load({ ...options, items: [below] });
        assert.equal(html.classList.contains('js-reveal'), false, JSON.stringify(options));
        assert.equal(below.classList.contains('reveal-pending'), false);
        assert.equal(observed.length, 0);
    }
    // Hepsi ilk ekrandaysa sınıf da eklenmez.
    const { html } = load({ items: [element(100, 'up')] });
    assert.equal(html.classList.contains('js-reveal'), false);
});

test('efekt anahtarları: belirme ve parallax hareket tercihine, parallax ayrıca telefona bağlı', () => {
    const { E } = load();
    assert.equal(E.revealEnabled({ intersectionObserver: true, reducedMotion: false }), true);
    assert.equal(E.revealEnabled({ intersectionObserver: true, reducedMotion: true }), false);
    assert.equal(E.revealEnabled({ intersectionObserver: false, reducedMotion: false }), false);
    assert.equal(E.parallaxEnabled({ reducedMotion: false, phone: false }), true);
    assert.equal(E.parallaxEnabled({ reducedMotion: true, phone: false }), false);
    assert.equal(E.parallaxEnabled({ reducedMotion: false, phone: true }), false);
    assert.equal(E.startsHidden({ top: 799 }, 800), false);
    assert.equal(E.startsHidden({ top: 800 }, 800), true);
});

test('aynı anda görünen kartlar 80 ms arayla, en çok 5 adım', () => {
    const { E } = load();
    assert.deepEqual([0, 1, 2, 3, 4, 5, 6, 9].map(E.delay), [0, 80, 160, 240, 320, 400, 400, 400]);
    assert.equal(E.delay(-2), 0);
});

test('parallax kaydırmanın %15\'i, en çok yüksekliğin %15\'i', () => {
    const { E } = load();
    assert.equal(E.parallaxOffset(0, 0, 600), 0);
    assert.equal(E.parallaxOffset(100, 0, 600), 15);
    assert.equal(E.parallaxOffset(600, 0, 600), 90);
    assert.equal(E.parallaxOffset(5000, 0, 600), 90, 'üst sınır %15');
    assert.equal(E.parallaxOffset(50, 200, 600), 0, 'öğeye gelinmeden kayma yok');
    assert.equal(E.parallaxOffset(100, 0, 0), 0);
});

test('yukarı çık 600 px\'ten sonra; halka ilerlemesi 0–1 arası', () => {
    const { E } = load();
    assert.equal(E.showBackToTop(600), false);
    assert.equal(E.showBackToTop(601), true);
    assert.equal(E.progress(0, 3000, 800), 0);
    assert.equal(E.progress(1100, 3000, 800), 0.5);
    assert.equal(E.progress(5000, 3000, 800), 1);
    assert.equal(E.progress(100, 700, 800), 0, 'kaydırılamayan sayfa');
});

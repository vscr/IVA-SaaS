// node --test IVA.HotelManagement.Tests/js/room-gallery.test.js
// Ortak oda galerisi (docs/GUEST_ROOM_CARDS.md §6): oda sayfası ve sihirbazın oda penceresi AYNI modülü kullanır.
// Sayaç "1 / N", önceki/sonraki sonda başa döner, kaydırma eşiği, ← / → (sağdan sola dilde ters), tam ekranda Esc ve
// Tab odak tuzağı. Saf kurallar sayfasız; satır içi galeri küçük bir sahte belgeyle gerçek olay bağlarıyla sınanır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/room-gallery.js'), 'utf8');

function loadPure() {
    const context = { window: {}, Math, String, Array, Object, parseInt };
    vm.runInNewContext(source, context);
    return context.window.RoomGallery;
}

// ----- Küçük sahte belge: galeri yalnız öznitelik seçicileri, olay dinleyicileri ve birkaç özellik kullanır -----
function fakeDom({ dir = 'ltr' } = {}) {
    const all = new Set();
    class El {
        constructor(attrs = {}) {
            this.attrs = { ...attrs }; this.listeners = {}; this.children = []; this.parent = null;
            this.textContent = ''; this.hidden = 'hidden' in attrs; this.scrollLeft = 0; all.add(this);
        }
        append(...kids) { kids.forEach(k => { k.parent = this; this.children.push(k); }); return this; }
        getAttribute(n) { return n in this.attrs ? String(this.attrs[n]) : null; }
        setAttribute(n, v) { this.attrs[n] = String(v); }
        removeAttribute(n) { delete this.attrs[n]; }
        hasAttribute(n) { return n in this.attrs; }
        set src(v) { this.attrs.src = v; } get src() { return this.attrs.src || ''; }
        addEventListener(t, fn) { (this.listeners[t] = this.listeners[t] || []).push(fn); }
        removeEventListener(t, fn) { this.listeners[t] = (this.listeners[t] || []).filter(f => f !== fn); }
        dispatch(type, extra = {}) {
            const e = { type, target: this, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, ...extra };
            for (let el = this; el; el = el.parent) (el.listeners[type] || []).slice().forEach(fn => fn.call(el, e));
            return e;
        }
        click() { return this.dispatch('click'); }
        descendants() { return this.children.flatMap(c => [c, ...c.descendants()]); }
        querySelectorAll(sel) {
            const m = /^\[([\w-]+)\]$/.exec(sel);
            return m ? this.descendants().filter(d => d.hasAttribute(m[1])) : [];
        }
        querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
        closest(sel) { for (let el = this; el; el = el.parent) if (sel === '.rg-thumbs' && el.attrs.class === 'rg-thumbs') return el; return null; }
        getBoundingClientRect() { return { left: 0, right: 100, top: 0, bottom: 10 }; }
        matches() { return false; }
        pause() {}
    }
    const html = new El({ dir });
    const document = {
        documentElement: html,
        createElement: () => new El(),
        contains: el => { for (let x = el; x; x = x.parent) if (x === document.body) return true; return false; },
        body: new El()
    };
    return { El, document };
}

// Sunucunun / markup() ürettiği yapıyla aynı öznitelikler.
function galleryDom(dom, count) {
    const { El } = dom;
    const root = new El({ 'data-rg': '' });
    const stage = new El({ 'data-rg-stage': '' });
    const open = new El({ 'data-rg-open': '' });
    const main = new El({ 'data-rg-main': '', src: 'a-0.jpg' });
    open.append(main);
    const prev = new El({ 'data-rg-step': '-1' }), next = new El({ 'data-rg-step': '1' });
    const pos = new El({ 'data-rg-pos': '' });
    stage.append(open, prev, next, pos);
    const list = new El({ class: 'rg-thumbs' });
    const thumbs = [];
    for (let i = 0; i < count; i++) {
        const li = new El();
        const b = new El({ 'data-rg-thumb': i, 'aria-pressed': i === 0 ? 'true' : 'false' });
        li.append(b); list.append(li); thumbs.push(b);
    }
    root.append(stage, list);
    dom.document.body.append(root);
    return { root, stage, open, main, prev, next, pos, thumbs };
}

function loadDom(opts) {
    const dom = fakeDom(opts);
    const context = { window: {}, document: dom.document, Math, String, Array, Object, parseInt };
    vm.runInNewContext(source, context);
    return { G: context.window.RoomGallery, dom };
}

const items = n => Array.from({ length: n }, (_, i) => ({ src: 'a-' + i + '.jpg', full: 'f-' + i + '.jpg', thumb: 't-' + i + '.jpg', alt: 'Foto ' + i }));
const pressed = thumbs => thumbs.map(t => t.getAttribute('aria-pressed'));

// ===== Saf kurallar =====

test('sayaç "1 / N"; sonda başa, başta sona döner; tek ya da hiç fotoğraf yoksa 0', () => {
    const { rules: R } = loadPure();
    assert.equal(R.position(0, 4), '1 / 4');
    assert.equal(R.position(3, 4), '4 / 4');
    assert.equal(R.position(0, 0), '');
    assert.equal(R.index(0, 1, 4), 1);
    assert.equal(R.index(3, 1, 4), 0);
    assert.equal(R.index(0, -1, 4), 3);
    assert.equal(R.index(2, 0, 4), 2);
    assert.equal(R.index(9, 0, 4), 1);
    assert.equal(R.index(0, 1, 1), 0);
    assert.equal(R.index(5, 1, 0), 0);
});

test('durum: ileri/geri sarar, tek fotoğrafta yerinde kalır; yalnız ok tuşları adım atar', () => {
    const { state } = loadPure();
    const s = state(3, 0);
    assert.equal(s.step(-1), 2);
    assert.equal(s.position(), '3 / 3');
    assert.equal(s.step(1), 0);
    assert.equal(s.go(7), 1);
    assert.equal(s.key('ArrowRight', false), true);
    assert.equal(s.index, 2);
    assert.equal(s.key('ArrowLeft', true), true);    // sağdan sola: ← sonraki
    assert.equal(s.index, 0);
    assert.equal(s.key('Enter', false), false);
    const one = state(1, 0);
    assert.equal(one.step(1), 0);
    assert.equal(one.key('ArrowRight', false), false);
});

test('kaydırma ve ok tuşları: eşik, dikey kaydırma yok sayılır, sağdan sola dilde yön ters', () => {
    const { rules: R } = loadPure();
    assert.equal(R.swipeStep(-80, 5, 40, false), 1);    // sola kaydır → sonraki
    assert.equal(R.swipeStep(80, 5, 40, false), -1);    // sağa kaydır → önceki
    assert.equal(R.swipeStep(-20, 0, 40, false), 0);    // eşik altı
    assert.equal(R.swipeStep(-60, 90, 40, false), 0);   // sayfa kaydırma (dikey baskın)
    assert.equal(R.swipeStep(-80, 5, 40, true), -1);
    assert.equal(R.keyStep('ArrowRight', false), 1);
    assert.equal(R.keyStep('ArrowLeft', false), -1);
    assert.equal(R.keyStep('ArrowLeft', true), 1);
    assert.equal(R.keyStep('Enter', false), 0);
});

test('tam ekran: Esc kapatır, oklar dil yönüyle adım atar, Tab pencerede döner', () => {
    const { rules: R } = loadPure();
    assert.deepEqual({ ...R.viewerKey('Escape', false) }, { close: true, step: 0 });
    assert.deepEqual({ ...R.viewerKey('ArrowRight', false) }, { close: false, step: 1 });
    assert.deepEqual({ ...R.viewerKey('ArrowRight', true) }, { close: false, step: -1 });
    assert.deepEqual({ ...R.viewerKey('a', false) }, { close: false, step: 0 });
    assert.equal(R.trapIndex(2, 3, false), 0);   // sondan başa
    assert.equal(R.trapIndex(0, 3, true), 2);    // baştan sona
    assert.equal(R.trapIndex(1, 3, false), -1);  // arada tarayıcı
    assert.equal(R.trapIndex(-1, 3, false), 0);  // odak dışarıdaysa içeri
    assert.equal(R.trapIndex(-1, 3, true), 2);
    assert.equal(R.trapIndex(0, 0, false), -1);
});

test('işaretleme: gerçek düğmeler, erişilebilir adlar, "1 / N" ve ilk küçük resim seçili', () => {
    const G = loadPure();
    const S = { label: '{0} fotoğrafları', prev: 'Önceki fotoğraf', next: 'Sonraki fotoğraf', open: 'Fotoğrafı tam ekran aç', photoPosition: 'Fotoğraf {0} / {1}' };
    const html = G.markup(items(3), S, { name: 'Bungalov <1>' });
    assert.match(html, /^<div class="rg" data-rg role="group" aria-label="Bungalov &lt;1&gt; fotoğrafları">/);
    assert.match(html, /<button type="button" class="rg-open" data-rg-open aria-label="Fotoğrafı tam ekran aç"><img class="rg-main" data-rg-main src="a-0.jpg" alt="Foto 0"/);
    assert.match(html, /<button type="button" class="rg-nav rg-prev" data-rg-step="-1" aria-label="Önceki fotoğraf">/);
    assert.match(html, /<button type="button" class="rg-nav rg-next" data-rg-step="1" aria-label="Sonraki fotoğraf">/);
    assert.match(html, /<span class="rg-pos" data-rg-pos aria-live="polite" aria-atomic="true">1 \/ 3<\/span>/);
    assert.match(html, /data-rg-thumb="0" aria-pressed="true" aria-label="Fotoğraf 1 \/ 3"/);
    assert.match(html, /data-rg-thumb="2" aria-pressed="false" aria-label="Fotoğraf 3 \/ 3"/);
    assert.match(html, /<img src="t-1.jpg" alt=""/);
    // Tek fotoğrafta ok, sayaç ve küçük resim yok; hiç yoksa boş.
    const single = G.markup(items(1), S, { name: 'A' });
    assert.equal(single.includes('data-rg-step'), false);
    assert.equal(single.includes('data-rg-pos'), false);
    assert.equal(single.includes('rg-thumbs'), false);
    assert.equal(G.markup([], S, {}), '');
});

// ===== Satır içi galeri (gerçek olay bağları) =====

test('önceki/sonraki ve küçük resim: görsel, sayaç ve aria-pressed birlikte değişir; sonda başa döner', () => {
    const { G, dom } = loadDom();
    const g = galleryDom(dom, 3);
    const ctl = G.mount(g.root, items(3), { strings: {} });
    g.next.click();
    assert.equal(g.main.getAttribute('src'), 'a-1.jpg');
    assert.equal(g.main.alt, 'Foto 1');
    assert.equal(g.pos.textContent, '2 / 3');
    assert.deepEqual(pressed(g.thumbs), ['false', 'true', 'false']);
    g.next.click(); g.next.click();
    assert.equal(g.pos.textContent, '1 / 3', 'sondan başa döner');
    g.prev.click();
    assert.equal(g.pos.textContent, '3 / 3', 'baştan sona döner');
    g.thumbs[1].click();
    assert.equal(ctl.index(), 1);
    assert.equal(g.pos.textContent, '2 / 3');
});

test('klavye: ← / → galeride adım atar, sağdan sola dilde ters; form alanında ve tek fotoğrafta yok sayılır', () => {
    const { G, dom } = loadDom();
    const g = galleryDom(dom, 4);
    G.mount(g.root, items(4), {});
    const e = g.next.dispatch('keydown', { key: 'ArrowRight' });
    assert.equal(e.defaultPrevented, true);
    assert.equal(g.pos.textContent, '2 / 4');
    g.next.dispatch('keydown', { key: 'ArrowLeft' });
    g.next.dispatch('keydown', { key: 'ArrowLeft' });
    assert.equal(g.pos.textContent, '4 / 4');
    assert.equal(g.next.dispatch('keydown', { key: 'Enter' }).defaultPrevented, false);

    const rtl = loadDom({ dir: 'rtl' });
    const r = galleryDom(rtl.dom, 4);
    rtl.G.mount(r.root, items(4), {});
    r.next.dispatch('keydown', { key: 'ArrowLeft' });
    assert.equal(r.pos.textContent, '2 / 4', 'sağdan sola: ← sonraki');
    // Düğmeler anlamıyla çalışır (dil yönü yalnız ok tuşu ve kaydırmada): "Sonraki" her dilde sonraki.
    r.next.click();
    assert.equal(r.pos.textContent, '3 / 4');
});

test('kaydırma (dokunma): yatay hareket bir adım; dikey kaydırma sayfayı kaydırır', () => {
    const { G, dom } = loadDom();
    const g = galleryDom(dom, 3);
    G.mount(g.root, items(3), {});
    g.stage.dispatch('touchstart', { touches: [{ clientX: 200, clientY: 100 }] });
    g.stage.dispatch('touchend', { changedTouches: [{ clientX: 120, clientY: 104 }] });
    assert.equal(g.pos.textContent, '2 / 3');
    g.stage.dispatch('touchstart', { touches: [{ clientX: 200, clientY: 100 }] });
    g.stage.dispatch('touchend', { changedTouches: [{ clientX: 150, clientY: 300 }] });
    assert.equal(g.pos.textContent, '2 / 3');
});

test('büyük görsel tam ekranı o fotoğrafta açar; kapanınca galeri görüntüleyicinin son fotoğrafına geçer', () => {
    const { G, dom } = loadDom();
    const g = galleryDom(dom, 3);
    const calls = [];
    G.openViewer = (list, index, opener, opts) => calls.push({ list, index, opener, opts });
    G.mount(g.root, items(3), { strings: { close: 'Kapat' }, name: 'Bungalov' });
    g.next.click();
    g.open.click();
    assert.equal(calls.length, 1);
    assert.equal(calls[0].index, 1);
    assert.equal(calls[0].opener, g.open, 'kapanınca odak açan düğmeye döner');
    assert.equal(calls[0].opts.strings.close, 'Kapat');
    calls[0].opts.onClose(2);
    assert.equal(g.pos.textContent, '3 / 3');
});

test('pencere yeniden çizilince eski galerinin ok tuşu dinleyicisi kendini kaldırır', () => {
    const { G, dom } = loadDom();
    const dialog = new dom.El();
    dom.document.body.append(dialog);
    const first = galleryDom(dom, 3);
    dialog.append(first.root);
    G.mount(first.root, items(3), { keyScope: dialog });
    // Oda değişti: eski galeri belgeden çıktı, yenisi aynı pencereye bağlandı.
    dialog.children = [];
    first.root.parent = null;
    const second = galleryDom(dom, 2);
    dialog.append(second.root);
    G.mount(second.root, items(2), { keyScope: dialog });
    dialog.dispatch('keydown', { key: 'ArrowRight' });
    assert.equal(second.pos.textContent, '2 / 2', 'yeni galeri adım atar (eski dinleyici engellemez)');
    assert.equal(dialog.listeners.keydown.length, 1);
});

// Panel Tema ekranı canlı önizlemesi (wwwroot/js/theme-preview.js): formdaki değerlerden kurulan değişken bloğu sunucunun
// ThemeMarkup.Variables çıktısıyla birebir aynı. Ortak tablo: theme-preview-samples.json (xUnit: ThemePreviewSamplesTests).
// Çalıştırma: node --test IVA.HotelManagement.Tests/js/theme-preview.test.js
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const preview = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'theme-preview.js'));
const samples = require(path.join(__dirname, 'theme-preview-samples.json'));

test('örnek tablosu: değişken bloğu ve yazı tipi adresi sunucuyla birebir', () => {
    assert.ok(samples.length >= 6);
    for (const s of samples) {
        const vars = preview.variables(s.values, s.dark, s.defaultAccent);
        assert.ok(vars, s.name);
        assert.equal(preview.cssText(vars), s.css, s.name);
        assert.equal(vars.fontsUrl, s.fontsUrl, s.name);
        assert.equal(vars.mode, s.values.mode, s.name);
    }
});

test('otomatik düğme yazısı ve koyu vurgu: accentOnDark yalnız vurgu değişmediyse', () => {
    const withOnDark = samples.filter(s => s.dark.accentOnDark);
    assert.ok(withOnDark.length >= 2);
    for (const s of withOnDark) {
        const vars = preview.variables(s.values, s.dark, s.defaultAccent);
        const accentText = vars.dark.find(p => p[0] === '--iva-accent-text')[1];
        const same = s.values.accent.toUpperCase() === s.defaultAccent.toUpperCase();
        assert.equal(accentText, same ? s.dark.accentOnDark : preview.normalizeColor(s.values.accent), s.name);
    }
    const light = preview.variables({ ...samples[0].values, primary: '#FFFFFF', accent: '#000000' }, samples[0].dark, '#C9A96E');
    assert.equal(light.light.find(p => p[0] === '--iva-primary-ink')[1], '#141414');
    assert.equal(light.light.find(p => p[0] === '--iva-accent-ink')[1], '#FFFFFF');
});

test('geçersiz değer: blok kurulmaz (önizleme son geçerli hâlinde kalır)', () => {
    const base = samples[0];
    assert.equal(preview.variables({ ...base.values, primary: '#12' }, base.dark, base.defaultAccent), null);
    assert.equal(preview.variables({ ...base.values, btnRadius: '4em' }, base.dark, base.defaultAccent), null);
    assert.equal(preview.variables({ ...base.values, fontBody: '' }, base.dark, base.defaultAccent), null);
    assert.equal(preview.variables(base.values, null, base.defaultAccent), null);
    assert.equal(preview.normalizeColor('#abc'), '#AABBCC');
    assert.equal(preview.normalizeColor('red'), null);
    assert.equal(preview.px('12'), '12px');
    assert.equal(preview.px(' 7 px '), '7px');
    assert.equal(preview.px('51'), null);
});

test('kutu ölçüsü: masaüstü 1280 küçültülür, telefon 390 gerçek boyut (dar kutuda küçülür)', () => {
    assert.deepEqual(preview.frameLayout('desktop', 640, 560), { width: 1280, height: 1120, scale: 0.5, offset: 0 });
    assert.deepEqual(preview.frameLayout('phone', 500, 560), { width: 390, height: 560, scale: 1, offset: 55 });
    const narrow = preview.frameLayout('phone', 343, 480);
    assert.equal(narrow.width, 390);
    assert.ok(narrow.scale < 1 && Math.abs(narrow.scale * 390 - 343) < 0.001);
    assert.equal(narrow.offset, 0);
});

// Küçük sahte belge: apply'ın iframe belgesine yazdıkları.
function fakeDocument(withDarkLink) {
    const head = { children: [], appendChild(el) { this.children.push(el); } };
    const attrs = {};
    const style = { textContent: 'old' };
    const fonts = { attrs: { href: 'https://fonts.googleapis.com/css2?family=Inter&display=swap', rel: 'stylesheet' } };
    fonts.getAttribute = n => fonts.attrs[n];
    fonts.setAttribute = (n, v) => { fonts.attrs[n] = v; };
    const darkLink = { attrs: { rel: 'stylesheet', href: '/css/theme-dark.css?v=1' }, disabled: false };
    darkLink.getAttribute = n => darkLink.attrs[n];
    const links = () => [fonts, ...(withDarkLink ? [darkLink] : []), ...head.children];
    return {
        head, style, fonts, darkLink,
        documentElement: { setAttribute(n, v) { attrs[n] = v; }, attrs },
        getElementById: id => (id === 'iva-theme' ? style : null),
        querySelector: sel => (sel.startsWith('link[href^="https://fonts.googleapis.com') ? fonts : null),
        querySelectorAll: () => links().map(l => {
            l.getAttribute = l.getAttribute || (n => (n === 'href' ? l.href : l.rel));
            return l;
        }),
        createElement: () => ({})
    };
}

test('apply: tema bloğu, data-mode, yazı tipi ve koyu stil iframe belgesine yazılır', () => {
    const dark = samples.find(s => s.values.mode === 'dark');
    const vars = preview.variables(dark.values, dark.dark, dark.defaultAccent);

    const doc = fakeDocument(false);
    assert.equal(preview.apply(doc, vars, '/css/theme-dark.css'), true);
    assert.equal(doc.style.textContent, dark.css);
    assert.equal(doc.documentElement.attrs['data-mode'], 'dark');
    assert.equal(doc.fonts.attrs.href, dark.fontsUrl);
    assert.equal(doc.head.children.length, 1);
    assert.equal(doc.head.children[0].href, '/css/theme-dark.css');

    // Açık moda dönünce sunucunun bağladığı koyu stil kapatılır.
    const light = samples.find(s => s.values.mode === 'light');
    const doc2 = fakeDocument(true);
    assert.equal(preview.apply(doc2, preview.variables(light.values, light.dark, light.defaultAccent), '/css/theme-dark.css'), true);
    assert.equal(doc2.documentElement.attrs['data-mode'], 'light');
    assert.equal(doc2.darkLink.disabled, true);
    assert.equal(doc2.head.children.length, 0);

    // Tema bloğu olmayan sayfa (başka sayfa / hata): uygulanmaz.
    const bare = fakeDocument(false);
    bare.getElementById = () => null;
    assert.equal(preview.apply(bare, vars, '/css/theme-dark.css'), false);
});

// ---- Büyük önizleme penceresi ----

test('büyük önizleme ölçüsü: 1920 ekranda masaüstü en az 0,7; telefon 390 px gerçek boyut ve ortada', () => {
    // Pencere 95vw, gövdenin iki yanında 1rem (16 px) boşluk.
    const box = w => Math.round(w * 0.95) - 32;
    const wide = preview.frameLayout('desktop', box(1920), Math.round(1080 * 0.9) - 120);
    assert.ok(wide.scale >= 0.7, 'ölçek ' + wide.scale);
    assert.equal(wide.width, 1280);
    const laptop = preview.frameLayout('desktop', box(1280), 600);
    assert.ok(laptop.scale >= 0.7 && laptop.scale < 1, 'ölçek ' + laptop.scale);
    const phone = preview.frameLayout('phone', box(1920), 850);
    assert.equal(phone.scale, 1);
    assert.equal(phone.offset, Math.round((box(1920) - 390) / 2));
    // Telefonda tam ekran pencere (375 px, iki yanda 8 px): sığacak kadar küçülür, taşmaz.
    const small = preview.frameLayout('phone', 375 - 16, 600);
    assert.ok(small.scale * small.width <= 359.0001);
});

test('odak tuzağı: Tab sondan başa, Shift+Tab baştan sona döner', () => {
    assert.equal(preview.trapIndex(4, 3, false), 0);
    assert.equal(preview.trapIndex(4, 0, true), 3);
    assert.equal(preview.trapIndex(4, 1, false), -1);
    assert.equal(preview.trapIndex(4, 2, true), -1);
    assert.equal(preview.trapIndex(4, -1, false), 0);
    assert.equal(preview.trapIndex(4, -1, true), 3);
    assert.equal(preview.trapIndex(0, 0, false), -1);
});

// Sahte DOM düğümü: appendChild / insertBefore / nextSibling / focus.
function node(name) {
    const n = {
        name, children: [], parentNode: null, focused: 0,
        get nextSibling() { const p = this.parentNode; if (!p) return null; const i = p.children.indexOf(this); return p.children[i + 1] || null; },
        appendChild(c) { return this.insertBefore(c, null); },
        insertBefore(c, ref) {
            if (c.parentNode) c.parentNode.children.splice(c.parentNode.children.indexOf(c), 1);
            const i = ref ? this.children.indexOf(ref) : -1;
            if (i < 0) this.children.push(c); else this.children.splice(i, 0, c);
            c.parentNode = this;
            return c;
        },
        focus() { n.focused++; focusLog.push(name); }
    };
    return n;
}
let focusLog = [];

function setup() {
    focusLog = [];
    const column = node('column');
    const before = node('before'), box = node('box'), after = node('after');
    column.appendChild(before); column.appendChild(box); column.appendChild(after);
    const slot = node('slot');
    const dialog = { open: false, showModal() { this.open = true; }, close() { this.open = false; } };
    const opener = node('opener');
    const toggles = [];
    const ctl = preview.largePreview({ dialog, slot, box, opener, onToggle: open => toggles.push(open) });
    return { column, before, box, after, slot, dialog, opener, toggles, ctl };
}

test('pencere: açınca kutu pencereye taşınır, kapanınca aynı yerine döner ve odak düğmeye geri gelir', () => {
    const t = setup();
    assert.equal(t.ctl.show(), true);
    assert.equal(t.dialog.open, true);
    assert.equal(t.box.parentNode, t.slot);
    assert.equal(t.ctl.isOpen(), true);
    assert.equal(t.ctl.show(), false, 'ikinci açma etkisiz');

    assert.equal(t.ctl.hide(), true);
    assert.equal(t.dialog.open, false);
    assert.deepEqual(t.column.children.map(c => c.name), ['before', 'box', 'after']);
    assert.equal(t.opener.focused, 1);
    assert.deepEqual(t.toggles, [true, false]);
    assert.equal(t.ctl.hide(), false, 'ikinci kapama etkisiz');
    assert.equal(t.opener.focused, 1);
});

test('pencere: Esc kapatır, Tab pencerede döner; kapalıyken tuşlara dokunmaz', () => {
    const t = setup();
    const a = node('a'), b = node('b'), c = node('c');
    const key = (k, shift) => ({ key: k, shiftKey: !!shift, prevented: false, preventDefault() { this.prevented = true; } });

    const idle = key('Escape');
    assert.equal(t.ctl.keydown(idle, [a, b, c], a), false);
    assert.equal(idle.prevented, false);

    t.ctl.show();
    const tab = key('Tab');
    assert.equal(t.ctl.keydown(tab, [a, b, c], c), true);
    assert.equal(tab.prevented, true);
    assert.deepEqual(focusLog, ['a']);
    const back = key('Tab', true);
    assert.equal(t.ctl.keydown(back, [a, b, c], a), true);
    assert.deepEqual(focusLog, ['a', 'c']);
    const middle = key('Tab');
    assert.equal(t.ctl.keydown(middle, [a, b, c], a), false);
    assert.equal(middle.prevented, false);

    const esc = key('Escape');
    assert.equal(t.ctl.keydown(esc, [a, b, c], b), true);
    assert.equal(esc.prevented, true);
    assert.equal(t.ctl.isOpen(), false);
    assert.equal(t.box.parentNode, t.column);
    assert.deepEqual(focusLog, ['a', 'c', 'opener']);
});

test('pencere: showModal yoksa open özniteliğiyle açılır', () => {
    const attrs = {};
    const dialog = { setAttribute: (n, v) => { attrs[n] = v; }, removeAttribute: n => { delete attrs[n]; } };
    const home = node('home'), box = node('box'), slot = node('slot');
    home.appendChild(box);
    const ctl = preview.largePreview({ dialog, slot, box, opener: null });
    ctl.show();
    assert.equal(attrs.open, '');
    ctl.hide();
    assert.equal('open' in attrs, false);
    assert.equal(box.parentNode, home);
});

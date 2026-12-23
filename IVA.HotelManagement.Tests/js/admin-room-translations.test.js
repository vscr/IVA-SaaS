// node --test IVA.HotelManagement.Tests/js/admin-room-translations.test.js
// Oda Çevirileri (16.11.2026 tasarım): "EN 3/4" sayımı, rozet seviyesi, kayıt gövdesi (uç değişmedi), durum metni
// ve liste filtresi. Üretim betiği DOM olmadan yüklenir; yalnız saf yardımcılar (window.RoomTranslations) çalışır.
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-room-translations.js'), 'utf8');

function load() {
    const context = { window: {} };
    vm.runInNewContext(source, context);
    return context.window.RoomTranslations;
}

test('yalnız sayılan alanlar (Türkçesi dolu) toplamdadır; boşluk dolu sayılmaz', () => {
    const t = load();
    const p = t.progress([
        { counted: true, value: 'Seaside' },
        { counted: true, value: '   ' },
        { counted: true, value: 'Double bed' },
        { counted: false, value: 'extra' }
    ]);
    assert.equal(p.done, 2);
    assert.equal(p.total, 3);
    assert.deepEqual({ ...t.progress([]) }, { done: 0, total: 0 });
});

test('seviye: tamam / yarım / boş', () => {
    const t = load();
    assert.equal(t.level({ done: 3, total: 3 }), 'full');
    assert.equal(t.level({ done: 0, total: 0 }), 'full');
    assert.equal(t.level({ done: 1, total: 3 }), 'partial');
    assert.equal(t.level({ done: 0, total: 3 }), 'empty');
});

test('kayıt gövdesi mevcut uçla aynı alan adlarını kullanır, eksik alan boş gider', () => {
    const t = load();
    assert.deepEqual({ ...t.payload('12', 'ar', { name: 'بنغل', desc: 'x' }) }, {
        roomId: 12, langCode: 'ar', name: 'بنغل', description: 'x', bedLayout: '', viewDescription: ''
    });
});

test('durum metni kaydedilmemiş dilleri sayar', () => {
    const t = load();
    assert.equal(t.statusText([]), 'Değişiklik yok.');
    assert.equal(t.statusText(['en', 'ar']), 'Kaydedilmemiş değişiklik: EN, AR');
});

test('liste filtresi: arama ve yalnızca eksikler', () => {
    const t = load();
    const room = { search: '101 deniz bungalov', missing: false };
    assert.equal(t.matches(room, '', false), true);
    assert.equal(t.matches(room, 'Deniz', false), true);
    assert.equal(t.matches(room, ' 101 ', false), true);
    assert.equal(t.matches(room, '202', false), false);
    assert.equal(t.matches(room, '', true), false);
    assert.equal(t.matches({ ...room, missing: true }, 'bung', true), true);
});

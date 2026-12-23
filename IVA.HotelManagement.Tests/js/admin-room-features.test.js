const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const features = require('../../IVA.HotelManagement.Web/wwwroot/js/pages/admin-room-features.js');

function deps(response) {
    const calls = [], successes = [], errors = [];
    const reorder = features.createReorder({
        fetch: async (url, init) => { calls.push({ url, init }); if (response instanceof Error) throw response; return response; },
        token: () => 'tok-123',
        success: t => successes.push(t),
        error: t => errors.push(t)
    });
    return { reorder, calls, successes, errors };
}

test('Reorder isteği antiforgery belirteciyle JSON sıra listesi gönderir', async () => {
    const d = deps({ ok: true, status: 200 });
    assert.equal(await d.reorder([7, 3, 5]), true);
    assert.equal(d.calls.length, 1);
    assert.equal(d.calls[0].url, '/Admin/RoomFeatureAssignment/Reorder');
    assert.equal(d.calls[0].init.method, 'POST');
    assert.equal(d.calls[0].init.credentials, 'same-origin');
    assert.equal(d.calls[0].init.headers.RequestVerificationToken, 'tok-123');
    assert.equal(d.calls[0].init.headers['Content-Type'], 'application/json');
    assert.equal(d.calls[0].init.body, '[7,3,5]');
    assert.deepEqual(d.successes, ['Sıralama kaydedildi.']);
    assert.deepEqual(d.errors, []);
});

test('409 gövdesindeki sade error metni bildirim olur; okunamazsa genel cümle', async () => {
    const busy = deps({ ok: false, status: 409, json: async () => ({ error: 'Rezervasyon kanalıyla eşitleme sürüyor; değişiklik kaydedilmedi.' }) });
    assert.equal(await busy.reorder([1]), false);
    assert.deepEqual(busy.errors, ['Rezervasyon kanalıyla eşitleme sürüyor; değişiklik kaydedilmedi.']);
    assert.deepEqual(busy.successes, []);

    const broken = deps({ ok: false, status: 409, json: async () => { throw new Error('not json'); } });
    assert.equal(await broken.reorder([1]), false);
    assert.deepEqual(broken.errors, [features.FAILED]);
});

test('diğer hata durumları ve ağ hatası ham ayrıntı göstermeden genel cümle verir', async () => {
    for (const response of [
        { ok: false, status: 400, json: async () => ({ error: 'antiforgery token invalid' }) },
        { ok: false, status: 500, json: async () => ({ error: 'NullReferenceException at ...' }) },
        new Error('Failed to fetch')]) {
        const d = deps(response);
        assert.equal(await d.reorder([2, 1]), false);
        assert.deepEqual(d.errors, [features.FAILED]);
    }
});

test('adet değişince form requestSubmit ile gönderilir (submit olayı tetiklenir)', () => {
    let requested = 0, submitted = 0;
    const input = { form: { requestSubmit() { requested++; }, submit() { submitted++; } } };
    assert.equal(features.autoSubmit(input), true);
    assert.equal(requested, 1);
    assert.equal(submitted, 0);
    assert.equal(features.autoSubmit({ form: null }), false);
});

function fakeList(ids) {
    const list = {
        children: [],
        insertBefore(node, ref) {
            this.children.splice(this.children.indexOf(node), 1);
            this.children.splice(this.children.indexOf(ref), 0, node);
        },
        appendChild(node) {
            this.children.splice(this.children.indexOf(node), 1);
            this.children.push(node);
        },
        querySelectorAll() { return this.children.slice(); },
        querySelector(sel) { return this.children.find(c => sel.includes('"' + c.id + '"')) || null; }
    };
    ids.forEach(id => list.children.push({
        id, parentNode: list,
        getAttribute: () => String(id),
        get previousElementSibling() { return list.children[list.children.indexOf(this) - 1] || null; },
        get nextElementSibling() { return list.children[list.children.indexOf(this) + 1] || null; }
    }));
    return list;
}

test('yukarı/aşağı düğmesi satırı taşır; kenarda yerinde kalır; geri alma eski sırayı kurar', () => {
    const list = fakeList([1, 2, 3]);
    const [a, , c] = list.children;
    assert.equal(features.move(a, 'up'), false);
    assert.equal(features.move(c, 'down'), false);
    assert.equal(features.move(c, 'up'), true);
    assert.deepEqual(features.orderedIds(list), [1, 3, 2]);
    assert.equal(features.move(a, 'down'), true);
    assert.deepEqual(features.orderedIds(list), [3, 1, 2]);
    features.restoreOrder(list, [1, 2, 3]);
    assert.deepEqual(features.orderedIds(list), [1, 2, 3]);
    assert.equal(features.sameOrder([1, 2], [1, 2]), true);
    assert.equal(features.sameOrder([1, 2], [2, 1]), false);
});

test('Manage görünümünde satır içi betik, style ve on* özniteliği yok; sayfa betiği bağlı', () => {
    const view = fs.readFileSync(path.join(__dirname, '../../IVA.HotelManagement.Web/Views/Admin/RoomFeatureAssignment/Manage.cshtml'), 'utf8');
    assert.doesNotMatch(view, /\sstyle\s*=/i);
    assert.doesNotMatch(view, /\son[a-z]+\s*=/i);
    assert.doesNotMatch(view, /<script(?![^>]*\ssrc=)[^>]*>/i);
    assert.match(view, /~\/js\/pages\/admin-room-features\.js/);
    assert.match(view, /~\/css\/pages\/admin-room-features\.css/);
    assert.match(view, /data-auto-submit/);
    assert.match(view, /data-move="up"/);
});

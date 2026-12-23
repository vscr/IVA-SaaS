// Bugün sayfası günlük durum kartı (wwwroot/js/pages/admin-dashboard-daily.js, 16.11.2026).
// Çalıştırma (depo kökünden, xUnit takımından ayrı): node --test IVA.HotelManagement.Tests/js/admin-dashboard-daily.test.js
// Takvimden taşınan giriş/çıkış aynı uç noktaya (UpdateDailyStatus) aynı alanlar ve antiforgery başlığıyla gider.
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const daily = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'pages', 'admin-dashboard-daily.js'));

function button(data) { return { disabled: false, dataset: Object.assign({ dailyStatus: '42', status: '2', date: '2026-11-16' }, data) }; }

function harness(options) {
    const log = { calls: [], notices: [], errors: [], refreshed: 0, asked: [] };
    const run = daily.createRunner({
        fetch: async (url, init) => {
            log.calls.push({ url, init });
            if (options.throws) throw new Error('ağ yok');
            return {
                redirected: !!options.redirected,
                json: async () => { if (options.notJson) throw new SyntaxError('html'); return options.response; }
            };
        },
        confirm: async (message) => { log.asked.push(message); return options.confirm !== false; },
        notice: (text) => log.notices.push(text),
        error: (text) => log.errors.push(text),
        refresh: async () => { log.refreshed++; },
        token: () => 'tok-123'
    });
    return { run, log };
}

test('giriş isteği takvimdeki uç noktaya id, newStatus, date ve antiforgery başlığıyla gider', () => {
    const req = daily.buildRequest({ dailyStatus: 7, status: 2, date: '2026-11-16' }, 'abc');
    assert.equal(req.url, '/Admin/Calendar/UpdateDailyStatus');
    assert.equal(req.init.method, 'POST');
    assert.equal(req.init.headers.RequestVerificationToken, 'abc');
    assert.equal(req.init.headers['Content-Type'], 'application/x-www-form-urlencoded');
    assert.deepEqual(Object.fromEntries(new URLSearchParams(req.init.body)), { id: '7', newStatus: '2', date: '2026-11-16' });
    assert.equal(daily.buildRequest({ dailyStatus: 7, status: 3, date: '2026-11-15' }, '').init.headers.RequestVerificationToken, undefined);
});

test('onaylanınca gönderir, sonucu ve KBS notunu bildirir, kartı tazeler', async () => {
    const { run, log } = harness({ response: { success: true, kbsNote: ' KBS bildirildi.' } });
    const b = button({ dailyConfirm: 'Giriş yapılsın mı?' });
    assert.equal(await run(b), 'done');
    assert.deepEqual(log.asked, ['Giriş yapılsın mı?']);
    assert.equal(log.calls.length, 1);
    assert.equal(log.calls[0].init.headers.RequestVerificationToken, 'tok-123');
    assert.deepEqual(log.notices, ['Misafirin girişi yapıldı. KBS bildirildi.']);
    assert.equal(log.refreshed, 1);
    assert.equal(b.disabled, true);   // kart yeniden çizilene kadar ikinci dokunuş gitmez
    assert.equal(daily.successText('3', ''), 'Misafirin çıkışı yapıldı.');
});

test('vazgeçilirse istek gitmez; meşgul düğme yok sayılır', async () => {
    const { run, log } = harness({ confirm: false, response: { success: true } });
    assert.equal(await run(button({ dailyConfirm: 'Emin misiniz?' })), 'cancelled');
    assert.equal(log.calls.length, 0);
    const busy = button({});
    busy.disabled = true;
    assert.equal(await run(busy), 'busy');
    assert.equal(log.calls.length, 0);
});

test('sunucu reddi, yetki yönlendirmesi ve bozuk yanıt hata olarak gösterilir, düğme yeniden açılır', async () => {
    for (const [options, message] of [
        [{ response: { success: false, message: 'Bugünkü kayıtlarda sadece giriş yap aksiyonu kullanılabilir.' } }, 'Bugünkü kayıtlarda sadece giriş yap aksiyonu kullanılabilir.'],
        [{ redirected: true }, 'Bu işlem için yetkiniz yok.'],
        [{ notJson: true }, 'Sunucu beklenmeyen bir yanıt verdi.'],
        [{ throws: true }, 'ağ yok']
    ]) {
        const { run, log } = harness(options);
        const b = button({});
        assert.equal(await run(b), 'failed');
        assert.deepEqual(log.errors, [message]);
        assert.equal(log.refreshed, 0);
        assert.equal(b.disabled, false);
    }
});

test('confirmation dialog also holds the double tap lock', async () => {
    let answer; let calls=0;
    const run=daily.createRunner({confirm:()=>new Promise(r=>answer=r),fetch:async()=>{calls++;return {json:async()=>({success:true})};},notice(){},error(){},refresh:async()=>{}});
    const b=button({dailyConfirm:'Giriş?'}), first=run(b);
    assert.equal(await run(b),'busy'); answer(true); assert.equal(await first,'done'); assert.equal(calls,1);
});

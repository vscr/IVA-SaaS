// Doluluk Takvimi gün bilgi penceresi, rezervasyonsuz günler (wwwroot/js/pages/admin-calendar-sheet.js, 26.11.2026).
// Çalıştırma (depo kökünden, xUnit takımından ayrı): node --test IVA.HotelManagement.Tests/js/admin-calendar-sheet.test.js
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const sheet = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'pages', 'admin-calendar-sheet.js'));
const money = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'money-format.js'));

const day = (over) => Object.assign({
    status: 'available', date: '2027-01-01', roomName: 'Bahçe Evi', roomCode: 'B1', roomId: '4',
    price: 1400, season: '', blockedSource: '', blockedStart: '', blockedEnd: '', externalUrl: '', guest: '', nights: '', isPast: false
}, over);
const actionsOf = (d, opts) => sheet.dayActions(d, opts).map(a => a.action || a.label);

test('boş gün: Hızlı Rezervasyon ve Bu Günü Kapat; geçmiş günde ve ön büroda düğme yok', () => {
    assert.deepEqual(actionsOf(day()), ['quick-reservation', 'block']);
    assert.deepEqual(actionsOf(day({ isPast: true })), []);
    assert.deepEqual(actionsOf(day(), { staffOnly: true }), []);
    const html = sheet.renderDay(day(), { staffOnly: true, money: money.display });
    assert.match(html, /class="rp rp-day rp-plain"/);
    assert.doesNotMatch(html, /data-sheet-action|rp-actions/);
});

test('elle kapatma: Kapatmayı Kaldır; ön büroda yok', () => {
    const d = day({ status: 'blocked', blockedSource: 'Manual' });
    assert.deepEqual(actionsOf(d), ['unblock']);
    assert.deepEqual(actionsOf(d, { staffOnly: true }), []);
    assert.match(sheet.renderDay(d), /Elle kapatıldı\./);
    assert.doesNotMatch(sheet.renderDay(d), /Manual/);
});

test('rezervasyonu girilmemiş Booking kapatması: Bu Tarihe Rezervasyon Ekle ve (kimlik varsa) Booking Extranet', () => {
    const d = day({ status: 'blocked', blockedSource: 'Booking', blockedStart: '2027-01-01', blockedEnd: '2027-01-04' });
    assert.deepEqual(actionsOf(d), ['booking-reservation']);
    assert.deepEqual(actionsOf(d, { bookingHotelId: '123&x' }), ['booking-reservation', "Booking Extranet'i Aç"]);
    assert.deepEqual(actionsOf(d, { bookingHotelId: '123', staffOnly: true }), ["Booking Extranet'i Aç"]);
    const html = sheet.renderDay(d, { bookingHotelId: '123&x' });
    assert.match(html, /Rezervasyon detayı henüz girilmemiş\./);
    assert.match(html, /Booking\.com tarafından kapatılmış\./);
    assert.match(html, /hotel_id=123%26x&amp;lang=en" target="_blank" rel="noopener noreferrer"/);
});

test('Airbnb kapatması: yalnız http(s) bağlantı "Airbnb\'de Göster" olur', () => {
    assert.deepEqual(actionsOf(day({ status: 'blocked', blockedSource: 'Airbnb', externalUrl: 'https://www.airbnb.com/hosting/r/1' })), ["Airbnb'de Göster"]);
    assert.deepEqual(actionsOf(day({ status: 'blocked', blockedSource: 'Airbnb', externalUrl: 'javascript:alert(1)' })), []);
    assert.match(sheet.renderDay(day({ status: 'blocked', blockedSource: 'Airbnb' })), /Airbnb tarafından kapatılmış\./);
});

test('gecelik fiyat kuruşu korur, sezon ve tarih yazılır', () => {
    for (const [price, expected] of [[1399.5, '₺1.399,50'], [1400, '₺1.400']]) {
        const html = sheet.renderDay(day({ price, season: 'Yaz' }), { money: money.display });
        assert.ok(html.includes('<strong>' + expected + '</strong>'), html);
        assert.match(html, /Gecelik fiyat/);
        assert.match(html, /Yaz/);
    }
    const html = sheet.renderDay(day(), { money: money.display });
    assert.match(html, /1 Ocak 2027/);
    assert.match(html, /Cuma/);
    assert.match(html, /Standart fiyat/);
    assert.match(html, /<span class="status-badge is-free">Müsait<\/span>/);
});

test('hücre değerleri kodlanır; düğmeler hücre değeri taşımaz', () => {
    const evil = '<img src=x onerror=alert(1)>';
    const html = sheet.renderDay(day({ roomName: evil, roomCode: evil, season: evil }), { money: money.display });
    assert.doesNotMatch(html, /<img/);
    assert.match(html, /&lt;img src=x onerror=alert\(1\)&gt;/);
    assert.doesNotMatch(html, /onclick|style=/);
    for (const button of html.match(/<button[^>]*>/g)) assert.match(button, /^<button type="button" class="btn rp-btn [\w-]+" data-sheet-action="[\w-]+">$/);
});

test('yükleniyor ve hata görünümü: Türkçe mesaj, boş pencere kalmaz', () => {
    assert.match(sheet.loading(), /aria-busy="true"/);
    assert.match(sheet.loading(), /yükleniyor/);
    const failed = sheet.failed('Rezervasyon bulunamadı; <b>silinmiş</b> olabilir.', '42');
    assert.match(failed, /role="alert"/);
    assert.match(failed, /&lt;b&gt;silinmiş&lt;\/b&gt;/);
    assert.match(failed, /href="\/Admin\/ReservationManagement\/Detail\/42"/);
    assert.doesNotMatch(sheet.failed('x', 'abc'), /Detail/);
});

test('düzen: telefonda varsayılan tablo; saklı eski "list" ya da bozuk değer sessizce varsayılana döner', () => {
    const fs = require('node:fs');
    const vm = require('node:vm');
    const source = fs.readFileSync(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'pages', 'admin-calendar.js'), 'utf8');
    const start = source.indexOf('    var LAYOUTS = ');
    const end = source.indexOf('    // Telefon/masaüstü sınırı geçilince', start);
    assert.ok(start > 0 && end > start);
    const run = (phone, stored, roomCount) => {
        const writes = [];
        const context = {
            window: { matchMedia: () => ({ matches: phone }) }, cfg: { roomCount },
            LAYOUT_KEY: 'pms_cal_layout', HIDDEN_KEY: 'pms_cal_hidden_rooms',
            readStored: key => stored[key] ?? null, writeStored: (k, v) => writes.push([k, v]),
            today: new Date(2026, 10, 26), calYear: 2026, calMonth: 11, tblCenter: new Date(2026, 10, 26),
            updateUrl() {}, loadView() {}
        };
        vm.runInNewContext(source.slice(start, end) + '\nthis.currentLayout = currentLayout; this.setCalendarLayout = setCalendarLayout;', context);
        return { context, writes };
    };
    assert.equal(run(true, {}, 2).context.currentLayout(), 'table');
    assert.equal(run(true, { pms_cal_layout_phone: 'list' }, 2).context.currentLayout(), 'table');
    assert.equal(run(true, { pms_cal_layout_phone: 'cards' }, 2).context.currentLayout(), 'cards');
    assert.equal(run(false, { pms_cal_layout: 'list' }, 2).context.currentLayout(), 'cards');
    assert.equal(run(false, { pms_cal_layout: 'list' }, 9).context.currentLayout(), 'table');
    assert.equal(run(false, { pms_cal_layout: 'cards' }, 9).context.currentLayout(), 'cards');
    const phone = run(true, {}, 2);
    phone.context.setCalendarLayout('list');
    assert.deepEqual(phone.writes, []);
    phone.context.setCalendarLayout('cards');
    assert.deepEqual(phone.writes, [['pms_cal_layout_phone', 'cards']]);
});

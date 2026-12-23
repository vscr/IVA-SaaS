// Doluluk Takvimi tablo şeritleri (wwwroot/js/pages/admin-calendar-bars.js).
// Çalıştırma (depo kökünden, xUnit takımından ayrı): node --test IVA.HotelManagement.Tests/js/admin-calendar-bars.test.js
// dotnet test bu dosyayı çalıştırmaz; AdminCalendarBarsTests yalnız kaynak denetimlerini yapar.
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const bars = require(path.join(__dirname, '..', '..', 'IVA.HotelManagement.Web', 'wwwroot', 'js', 'pages', 'admin-calendar-bars.js'));

// 10–16 Kasım 2026 (7 gün), bugün 13 Kasım.
const dates = Array.from({ length: 7 }, (_, i) => new Date(2026, 10, 10 + i));
const today = new Date(2026, 10, 13);
const iso = (d) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}T00:00:00`;

function free(i) { return { date: iso(dates[i]), status: 'available' }; }
function night(i, status, id, extra) {
    return Object.assign({ date: iso(dates[i]), status, reservationId: id, reservationStatus: 'Confirmed', guestName: 'Ayşe Yılmaz', nightCount: 3, guestCount: 2, source: 'Direct' }, extra || {});
}
function block(i, source, start, end, extra) {
    return Object.assign({ date: iso(dates[i]), status: 'blocked', blockedSource: source, blockedStartDate: start, blockedEndDate: end, guestName: source === 'Manual' ? 'Kapalı' : source + ' - Kapalı' }, extra || {});
}

test('ardışık geceler tek şerit, çıkış günü boş kalır', () => {
    const days = [
        free(0),
        night(1, 'checkin', 7), night(2, 'occupied', 7), night(3, 'occupied', 7),
        night(4, 'checkout', 7),
        free(5), free(6)
    ];
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs.length, 1);
    assert.deepEqual([segs[0].start, segs[0].end, segs[0].span], [1, 3, 3]);
    assert.equal(segs[0].kind, 'reservation');
    assert.equal(segs[0].label, 'Onaylı');
    assert.equal(segs[0].tone, 'confirmed');
    assert.equal(segs[0].continuesLeft, false);
    assert.equal(segs[0].continuesRight, false);
    assert.equal(segs[0].checkIn.getTime(), dates[1].getTime());
    assert.equal(segs[0].checkOut.getTime(), dates[4].getTime());
});

test('aynı gün çıkış + giriş iki ayrı şerit olur, giren misafirin adı tam etiketten alınır', () => {
    const days = [
        night(0, 'checkin', 1, { nightCount: 2, guestName: 'Mehmet Kaya' }),
        night(1, 'occupied', 1, { nightCount: 2, guestName: 'Mehmet Kaya' }),
        night(2, 'checkin-checkout', 2, {
            reservationStatus: 'CheckedIn', nightCount: 4,
            guestName: '↑ Mehmet K. / ↓ Zeynep A.', fullGuestLabel: '↑ Mehmet Kaya (çıkış) / ↓ Zeynep Arslan (giriş)'
        }),
        night(3, 'occupied', 2, { reservationStatus: 'CheckedIn', guestName: 'Zeynep Arslan', nightCount: 4 }),
        night(4, 'occupied', 2, { reservationStatus: 'CheckedIn', guestName: 'Zeynep Arslan', nightCount: 4 }),
        night(5, 'occupied', 2, { reservationStatus: 'CheckedIn', guestName: 'Zeynep Arslan', nightCount: 4 }),
        night(6, 'checkout', 2)
    ];
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs.length, 2);
    assert.deepEqual([segs[0].start, segs[0].end], [0, 1]);
    assert.deepEqual([segs[1].start, segs[1].end], [2, 5]);
    assert.equal(segs[1].guest, 'Zeynep Arslan');
    assert.equal(segs[1].label, 'Konaklıyor');
    assert.equal(segs[1].tone, 'staying');
    assert.equal(bars.barText(segs[1]), 'Zeynep A. · Konaklıyor');
    assert.equal(bars.barText(segs[0]), 'Onaylı', 'dar şeritte yalnız durum yazar');
});

test('aralık dışına taşan konaklama iki kenarda da devam eder', () => {
    const days = dates.map((_, i) => night(i, 'occupied', 9, { nightCount: 20, reservationStatus: 'CheckedIn' }));
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs.length, 1);
    assert.equal(segs[0].continuesLeft, true, 'ilk gün giriş değil');
    assert.equal(segs[0].checkIn, null);
    // Sonraki gün bilinmiyor ve giriş görünmüyor: sağ kenar bilinmez sayılmaz, komşu gün verilirse ona bakılır.
    const withNext = bars.buildSegments(days, dates, { today, nextDay: night(0, 'occupied', 9) });
    assert.equal(withNext[0].continuesRight, true);
    assert.equal(withNext[0].checkOut, null);
    const endsAtEdge = bars.buildSegments(days, dates, { today, nextDay: night(0, 'checkout', 9) });
    assert.equal(endsAtEdge[0].continuesRight, false);
});

test('sağ kenarda başlayan rezervasyon gece sayısından taşma bilgisini alır', () => {
    const days = [free(0), free(1), free(2), free(3), free(4), night(5, 'checkin', 4, { nightCount: 5 }), night(6, 'occupied', 4, { nightCount: 5 })];
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs[0].continuesRight, true);
    const short = bars.buildSegments(
        [free(0), free(1), free(2), free(3), free(4), night(5, 'checkin', 4, { nightCount: 2 }), night(6, 'occupied', 4, { nightCount: 2 })],
        dates, { today });
    assert.equal(short[0].continuesRight, false);
});

test('önceki gün verilirse sol kenar ona göre belirlenir', () => {
    const days = [night(0, 'checkin', 5), night(1, 'occupied', 5), free(2), free(3), free(4), free(5), free(6)];
    assert.equal(bars.buildSegments(days, dates, { prevDay: night(0, 'occupied', 5) })[0].continuesLeft, true);
    assert.equal(bars.buildSegments(days, dates, { prevDay: free(0) })[0].continuesLeft, false);
});

test('kapalı blok "Kapalı" şerididir; aynı kaynak birleşir, farklı kaynak ayrılır, kaynak ipucunda görünür', () => {
    const days = [
        block(0, 'Manual', '2026-11-10T00:00:00', '2026-11-11T00:00:00'),
        block(1, 'Manual', '2026-11-11T00:00:00', '2026-11-12T00:00:00'),
        block(2, 'Airbnb', '2026-11-12T00:00:00', '2026-11-15T00:00:00'),
        block(3, 'Airbnb', '2026-11-12T00:00:00', '2026-11-15T00:00:00'),
        block(4, 'Airbnb', '2026-11-12T00:00:00', '2026-11-15T00:00:00'),
        free(5), free(6)
    ];
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs.length, 2);
    assert.deepEqual(segs.map((s) => [s.start, s.end, s.kind, s.label, s.tone]),
        [[0, 1, 'block', 'Kapalı', 'closed'], [2, 4, 'block', 'Kapalı', 'closed']]);
    assert.equal(segs[1].guest, '', '"Airbnb - Kapalı" misafir adı sayılmaz');
    assert.equal(bars.barText(segs[1]), 'Kapalı');
    const text = bars.barDescription(segs[1], 'Oda 101', {});
    assert.match(text, /Kapalı/);
    assert.match(text, /Kaynak: Airbnb \(takvim bağlantısı\)/);
    assert.match(text, /12 Kas/);
    assert.match(text, /15 Kas/);
});

test('kapalı bloğun kenar taşması blok tarihlerinden bulunur', () => {
    const days = dates.map((_, i) => block(i, 'Manual', '2026-11-01T00:00:00', '2026-11-30T00:00:00'));
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs.length, 1);
    assert.equal(segs[0].continuesLeft, true);
    assert.equal(segs[0].continuesRight, true);
    const exact = bars.buildSegments(dates.map((_, i) => block(i, 'Manual', '2026-11-10T00:00:00', '2026-11-17T00:00:00')), dates, { today });
    assert.equal(exact[0].continuesLeft, false);
    assert.equal(exact[0].continuesRight, false);
});

test('rezervasyona bağlı kanal kapatması rezervasyon şeridi olur', () => {
    const days = [
        block(0, 'Booking', '2026-11-10T00:00:00', '2026-11-12T00:00:00', { reservationId: 11, reservationStatus: 'Confirmed', guestName: 'John Smith', nightCount: 2, source: 'Booking' }),
        block(1, 'Booking', '2026-11-10T00:00:00', '2026-11-12T00:00:00', { reservationId: 11, reservationStatus: 'Confirmed', guestName: 'John Smith', nightCount: 2, source: 'Booking' }),
        free(2), free(3), free(4), free(5), free(6)
    ];
    const segs = bars.buildSegments(days, dates, { today });
    assert.equal(segs.length, 1);
    assert.equal(segs[0].kind, 'reservation');
    assert.equal(segs[0].label, 'Onaylı');
    assert.equal(segs[0].guest, 'John Smith');
    assert.match(bars.barDescription(segs[0], 'Oda 2', { Booking: 'Booking.com' }), /Kaynak: Booking\.com/);
});

test('durum etiketleri ve tonlar', () => {
    assert.deepEqual(bars.reservationTone('Pending'), { tone: 'pending', label: 'Onay bekliyor' });
    assert.deepEqual(bars.reservationTone('Confirmed'), { tone: 'confirmed', label: 'Onaylı' });
    assert.deepEqual(bars.reservationTone('CheckedIn'), { tone: 'staying', label: 'Konaklıyor' });
    assert.deepEqual(bars.reservationTone('CheckedOut'), { tone: 'done', label: 'Çıkış yaptı' });
    assert.deepEqual(bars.reservationTone(2), { tone: 'staying', label: 'Konaklıyor' });
});

test('geçmiş geceler: tamamı geçmiş şerit ve bugünü kesen şerit', () => {
    const past = bars.buildSegments([night(0, 'checkin', 1), night(1, 'occupied', 1), night(2, 'checkout', 1), free(3), free(4), free(5), free(6)], dates, { today });
    assert.equal(past[0].allPast, true);
    assert.equal(past[0].todayIndex, -1);
    const crossing = bars.buildSegments([free(0), free(1), night(2, 'checkin', 3), night(3, 'occupied', 3), night(4, 'occupied', 3), night(5, 'checkout', 3), free(6)], dates, { today });
    assert.equal(crossing[0].allPast, false);
    assert.equal(crossing[0].pastNights, 1);
    assert.equal(crossing[0].todayIndex, 3);
});

test('ipucu tam bilgiyi düz metin olarak verir (HTML kaçırma çizimde yapılır)', () => {
    const days = [night(0, 'checkin', 1, { guestName: '<img src=x onerror=alert(1)> Ali', nightCount: 2, guestCount: 3, source: 'Phone' }), night(1, 'occupied', 1, { nightCount: 2 }), night(2, 'checkout', 1), free(3), free(4), free(5), free(6)];
    const seg = bars.buildSegments(days, dates, { today })[0];
    const text = bars.barDescription(seg, 'Oda 1', { Phone: 'Telefon' });
    assert.ok(text.startsWith('Oda 1 · <img src=x onerror=alert(1)> Ali · Onaylı · 3 kişi · 2 gece · Kaynak: Telefon'));
    assert.match(text, /Giriş 10 Kas, çıkış 12 Kas$/);
});

test('kısa ad: ad + soyadın baş harfi', () => {
    assert.equal(bars.shortName('Ayşe Yılmaz'), 'Ayşe Y.');
    assert.equal(bars.shortName('  Ali  '), 'Ali');
    assert.equal(bars.shortName('Ayşe Nur Yılmaz'), 'Ayşe Y.');
});

test('eksik gün (veri yok) şeridi böler', () => {
    const days = [night(0, 'checkin', 1), null, night(2, 'occupied', 1), free(3), free(4), free(5), free(6)];
    const segs = bars.buildSegments(days, dates, { today });
    assert.deepEqual(segs.map((s) => [s.start, s.end]), [[0, 0], [2, 2]]);
});

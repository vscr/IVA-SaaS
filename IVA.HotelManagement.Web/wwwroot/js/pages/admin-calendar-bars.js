// ===== Admin/Calendar — tablo düzeni rezervasyon şeritleri (05.11.2026) =====
// Tablo düzeninde aynı rezervasyonun (ya da aynı kaynaklı kapatmanın) ardışık geceleri tek bir yatay şerit olur.
// Bu dosya yalnız hesaplama yapar (DOM'a dokunmaz): admin-calendar.js şeritleri çizer, Node testleri
// (IVA.HotelManagement.Tests/js/admin-calendar-bars.test.js) aynı işlevleri doğrudan çağırır.
//
// Gün verisi CalendarService'ten gelir; bir gün o gecenin sahibini gösterir:
//  - occupied / checkin / checkin-checkout → reservationId'deki rezervasyonun gecesi (aynı gün çıkış + girişte
//    reservationId giren rezervasyondur, çıkan rezervasyonun son gecesi bir önceki gündür),
//  - checkout → gece değil (çıkış günü boş görünür),
//  - blocked → kapatma; kanal kapatması bir rezervasyona bağlıysa (reservationId) o rezervasyonun gecesidir.
(function (root) {
    'use strict';

    var NIGHT_STATUSES = ['occupied', 'checkin', 'checkin-checkout'];

    var STATUS_TONES = {
        pending: { tone: 'pending', label: 'Onay bekliyor' },
        confirmed: { tone: 'confirmed', label: 'Onaylı' },
        checkedin: { tone: 'staying', label: 'Konaklıyor' },
        checkedout: { tone: 'done', label: 'Çıkış yaptı' }
    };

    function reservationTone(status) {
        var raw = String(status == null ? '' : status).toLowerCase();
        if (raw === '0') raw = 'pending';
        else if (raw === '1') raw = 'confirmed';
        else if (raw === '2' || raw === 'checked_in') raw = 'checkedin';
        else if (raw === '3' || raw === 'checked_out') raw = 'checkedout';
        return STATUS_TONES[raw] || STATUS_TONES.confirmed;
    }

    // Şeridin anahtarı: aynı anahtarlı ardışık geceler tek şerit olur. null → gece boş.
    function nightKey(day) {
        if (!day) return null;
        var hasRes = day.reservationId !== null && day.reservationId !== undefined && day.reservationId !== '';
        if (day.status === 'blocked') {
            return hasRes ? 'r:' + day.reservationId : 'b:' + (day.blockedSource || '');
        }
        if (NIGHT_STATUSES.indexOf(day.status) >= 0) {
            return hasRes ? 'r:' + day.reservationId : 'g:' + (day.guestName || '');
        }
        return null;
    }

    function dateOnly(value) {
        if (!value) return null;
        var text = String(value).substring(0, 10);
        var parts = text.split('-');
        if (parts.length !== 3) return null;
        return new Date(Number(parts[0]), Number(parts[1]) - 1, Number(parts[2]));
    }

    function sameDay(a, b) { return !!a && !!b && a.getTime() === b.getTime(); }

    function addDays(date, n) {
        var d = new Date(date);
        d.setDate(d.getDate() + n);
        return d;
    }

    // "Ayşe Yılmaz" → "Ayşe Y." (sunucudaki GetShortName ile aynı kural).
    function shortName(fullName) {
        var parts = String(fullName || '').trim().split(/\s+/).filter(Boolean);
        if (parts.length <= 1) return parts.join('');
        return parts[0] + ' ' + parts[parts.length - 1].charAt(0) + '.';
    }

    // Aynı gün çıkış + giriş gününde guestName birleşik etikettir ("↑ A / ↓ B"); giren misafirin tam adı
    // fullGuestLabel'dan alınır ("↑ Ad (çıkış) / ↓ Ad (giriş)").
    function incomingGuest(day) {
        var label = String(day.fullGuestLabel || '');
        var m = /↓\s*(.+?)\s*\(giriş\)\s*$/.exec(label);
        if (m) return m[1];
        var g = /↓\s*(.+)$/.exec(String(day.guestName || ''));
        return g ? g[1].trim() : '';
    }

    function guestOf(day) {
        if (!day) return '';
        if (day.status === 'checkin-checkout') return incomingGuest(day);
        var name = String(day.guestName || '');
        if (day.status === 'blocked' && /(^| - )Kapalı$/.test(name)) return '';   // "Airbnb - Kapalı", "Kapalı"
        return name;
    }

    // days: görünen aralığın gün verileri (eksik gün null), dates: aynı uzunlukta Date dizisi (yerel gece yarısı),
    // options.prevDay / options.nextDay: aralığın hemen dışındaki günler (bilinmiyorsa null), options.today: Date.
    function buildSegments(days, dates, options) {
        options = options || {};
        var today = options.today ? new Date(options.today) : null;
        if (today) today.setHours(0, 0, 0, 0);
        var segments = [];
        var i = 0;
        while (i < days.length) {
            var key = nightKey(days[i]);
            if (!key) { i++; continue; }
            var start = i;
            while (i + 1 < days.length && nightKey(days[i + 1]) === key) i++;
            segments.push(describe(days, dates, start, i, key, options, today));
            i++;
        }
        return segments;
    }

    function describe(days, dates, start, end, key, options, today) {
        var first = days[start];
        var last = days[end];
        var isBlock = key.charAt(0) === 'b';
        var lastIndex = days.length - 1;

        // Sol kenar: aralık dışından devam ediyor mu?
        var continuesLeft = false;
        if (start === 0) {
            if (options.prevDay) continuesLeft = nightKey(options.prevDay) === key;
            else if (first.status === 'blocked') {
                var bs = dateOnly(first.blockedStartDate);
                continuesLeft = !!bs && bs < dates[0];
            } else continuesLeft = first.status === 'occupied';
        }

        // Sağ kenar: aralık dışına taşıyor mu?
        var continuesRight = false;
        if (end === lastIndex) {
            if (options.nextDay) continuesRight = nightKey(options.nextDay) === key;
            else if (last.status === 'blocked' && !(last.reservationId)) {
                var be = dateOnly(last.blockedEndDate);           // bitiş hariç (EndDate > gece)
                continuesRight = !!be && be > addDays(dates[end], 1);
            } else if (!continuesLeft && Number(first.nightCount) > 0) {
                continuesRight = start + Number(first.nightCount) - 1 > end;
            }
        }

        // Görünen ilk gecede misafir adı yoksa (ör. kanal kapatma etiketi) şeridin diğer gecelerine bakılır.
        var guest = '';
        for (var k = start; k <= end && !guest; k++) guest = guestOf(days[k]);

        var info = isBlock
            ? { tone: 'closed', label: 'Kapalı' }
            : reservationTone(first.reservationStatus);

        var pastNights = 0;
        if (today) {
            for (var p = start; p <= end; p++) if (dates[p] < today) pastNights++;
        }
        var span = end - start + 1;

        var todayIndex = -1;
        if (today) {
            for (var t = start; t <= end; t++) if (sameDay(dates[t], today)) todayIndex = t;
        }

        return {
            key: key,
            start: start,
            end: end,
            span: span,
            kind: isBlock ? 'block' : 'reservation',
            tone: info.tone,
            label: info.label,
            guest: guest,
            reservationId: isBlock ? null : first.reservationId,
            nightCount: first.nightCount != null ? Number(first.nightCount) : null,
            guestCount: first.guestCount != null ? Number(first.guestCount) : null,
            source: first.source || null,
            blockedSource: first.status === 'blocked' ? (first.blockedSource || null) : null,
            continuesLeft: continuesLeft,
            continuesRight: continuesRight,
            // Giriş/çıkış tarihi yalnız şerit o kenarda bitiyorsa bilinir.
            checkIn: continuesLeft ? null : dates[start],
            checkOut: continuesRight ? null : addDays(dates[end], 1),
            pastNights: pastNights,
            allPast: pastNights === span,
            todayIndex: todayIndex
        };
    }

    // Şeridin üzerindeki yazı: sığarsa "Ayşe Y. · Konaklıyor", değilse yalnız durum (CSS üç noktayla kısaltır).
    var NAME_MIN_SPAN = 4;
    function barText(segment) {
        if (segment.guest && segment.span >= NAME_MIN_SPAN) return shortName(segment.guest) + ' · ' + segment.label;
        return segment.label;
    }

    var BLOCK_SOURCE_NAMES = { Manual: 'Elle kapatma', Booking: 'Booking.com', Airbnb: 'Airbnb (takvim bağlantısı)' };

    function formatShort(date) {
        return date.toLocaleDateString('tr-TR', { day: 'numeric', month: 'short' });
    }

    // İpucu ve erişilebilir ad: her zaman tam bilgi (düz metin; HTML'e eklenirken esc() ile kaçırılır).
    function barDescription(segment, roomName, sourceNames) {
        sourceNames = sourceNames || {};
        var parts = [String(roomName || '')];
        if (segment.kind === 'block') {
            parts.push('Kapalı');
            if (segment.blockedSource) {
                parts.push('Kaynak: ' + (BLOCK_SOURCE_NAMES[segment.blockedSource] || sourceNames[segment.blockedSource] || segment.blockedSource));
            }
        } else {
            if (segment.guest) parts.push(segment.guest);
            parts.push(segment.label);
            if (segment.guestCount) parts.push(segment.guestCount + ' kişi');
            if (segment.nightCount) parts.push(segment.nightCount + ' gece');
            var source = segment.source || segment.blockedSource;
            if (source) parts.push('Kaynak: ' + (sourceNames[source] || source));
        }
        var from = segment.checkIn ? formatShort(segment.checkIn) : '…';
        var to = segment.checkOut ? formatShort(segment.checkOut) : '…';
        parts.push(segment.kind === 'block' ? from + ' – ' + to : 'Giriş ' + from + ', çıkış ' + to);
        return parts.filter(Boolean).join(' · ');
    }

    var api = {
        nightKey: nightKey,
        buildSegments: buildSegments,
        shortName: shortName,
        barText: barText,
        barDescription: barDescription,
        reservationTone: reservationTone,
        NAME_MIN_SPAN: NAME_MIN_SPAN
    };

    if (typeof module === 'object' && module.exports) module.exports = api;
    else root.AdminCalendarBars = api;
})(typeof window !== 'undefined' ? window : this);

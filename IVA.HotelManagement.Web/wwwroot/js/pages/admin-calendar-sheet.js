// ===== Admin/Calendar — gün bilgi penceresi (26.11.2026) =====
// Takvimde bir güne tıklanınca açılan pencere Bugün sayfasının rezervasyon önizlemesiyle aynı görünümdedir (.dash-sheet,
// .rp-*: css/pages/admin-reservation-sheet.css).
//  - Rezervasyonlu gün: içerik sunucuda üretilir (/Admin/Calendar/ReservationSheet → _ReservationPreview /
//    _GroupReservationPreview). Burada yalnız yükleniyor ve hata görünümü var; rezervasyon HTML'i JS'te yazılmaz.
//  - Rezervasyonsuz gün (boş, elle kapatma, rezervasyonu girilmemiş Booking/Airbnb kapatması): içerik bu dosyada.
// Bu dosya DOM'a dokunmaz; admin-calendar.js pencereyi açar ve düğmeleri (data-sheet-action) bağlar. Hücre değerleri
// (oda adı, sezon, kanal bağlantısı) kullanıcı girdisi taşıyabilir: metin esc(), bağlantı safeUrl() ile yazılır; düğmeler
// hücre değeri taşımaz, admin-calendar.js işlemi pencerenin açıldığı hücreden okur.
// Node testleri: IVA.HotelManagement.Tests/js/admin-calendar-sheet.test.js
(function (root) {
    'use strict';

    function esc(value) {
        return String(value == null ? '' : value)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    function isSafeUrl(value) { return /^https?:\/\//i.test(String(value || '')); }
    function safeUrl(value) { return isSafeUrl(value) ? esc(value) : ''; }

    // Gün durumu (CalendarService): çıkış günü boş gün sayılır (admin-calendar.js "checkout" → "available" verir).
    var DAY_STATUS = {
        'available': { cls: 'is-free', text: 'Müsait' },
        'occupied': { cls: 'is-busy', text: 'Dolu' },
        'checkin': { cls: 'is-turnover', text: 'Giriş günü' },
        'checkin-checkout': { cls: 'is-turnover', text: 'Çıkış + giriş' },
        'blocked': { cls: 'is-closed', text: 'Kapalı gün' }
    };

    // Kapatma kaynağı (BlockedDate.Source): "Manual" (takvim / toplu kapatma), "Booking", "Airbnb" (iCal). İç kod yazılmaz.
    function blockedText(source) {
        if (source === 'Booking') return 'Booking.com tarafından kapatılmış.';
        if (source === 'Airbnb') return 'Airbnb tarafından kapatılmış.';
        if (source === 'Manual') return 'Elle kapatıldı.';
        return source ? source + ' tarafından kapatılmış.' : 'Kapatılmış.';
    }

    function parseDay(value) {
        var m = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(value || ''));
        return m ? new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3])) : null;
    }

    function bookingExtranetUrl(hotelId) {
        return 'https://admin.booking.com/hotel/hoteladmin/extranet_ng/manage/search_reservations.html?source=nav&upcoming_reservations=1&hotel_id=' +
            encodeURIComponent(String(hotelId)) + '&lang=en';
    }

    // Bugünkü kurallar aynen (26.11.2026 öncesi showDayDetail): geçmiş günde ve ön büroda kapatma / rezervasyon yok;
    // Booking Extranet bağlantısı otelin Booking kimliği varsa; kanal bağlantısı yalnız http(s).
    // d: { status, date, roomName, roomId, blockedSource, externalUrl, isPast }  opts: { staffOnly, bookingHotelId }
    function dayActions(d, opts) {
        opts = opts || {};
        var actions = [];
        var canChange = !d.isPast && !opts.staffOnly;
        if (d.status === 'blocked' && d.blockedSource === 'Booking') {
            if (canChange)
                actions.push({ action: 'booking-reservation', cls: 'rp-btn-primary', icon: 'bi-calendar-plus', label: 'Bu Tarihe Rezervasyon Ekle' });
            if (opts.bookingHotelId)
                actions.push({ href: bookingExtranetUrl(opts.bookingHotelId), cls: 'rp-btn-secondary', icon: 'bi-box-arrow-up-right', label: "Booking Extranet'i Aç" });
        } else if (d.status !== 'available' && isSafeUrl(d.externalUrl)) {
            actions.push({ href: String(d.externalUrl), cls: 'rp-btn-secondary', icon: 'bi-box-arrow-up-right', label: "Airbnb'de Göster" });
        }
        if (canChange && d.status === 'available') {
            actions.push({ action: 'quick-reservation', cls: 'rp-btn-primary', icon: 'bi-calendar-plus', label: 'Hızlı Rezervasyon' });
            actions.push({ action: 'block', cls: 'rp-btn-danger', icon: 'bi-lock', label: 'Bu Günü Kapat' });
        } else if (canChange && d.status === 'blocked' && d.blockedSource === 'Manual') {
            actions.push({ action: 'unblock', cls: 'rp-btn-success', icon: 'bi-unlock', label: 'Kapatmayı Kaldır' });
        }
        return actions;
    }

    function actionHtml(a) {
        var inner = '<i class="bi ' + esc(a.icon) + '" aria-hidden="true"></i> ' + esc(a.label);
        return a.href
            ? '<a class="btn rp-btn ' + esc(a.cls) + '" href="' + safeUrl(a.href) + '" target="_blank" rel="noopener noreferrer">' + inner + '</a>'
            : '<button type="button" class="btn rp-btn ' + esc(a.cls) + '" data-sheet-action="' + esc(a.action) + '">' + inner + '</button>';
    }

    // Rezervasyonsuz günün penceresi. opts.money: tutar biçimi (window.MoneyFormat.display).
    function renderDay(d, opts) {
        opts = opts || {};
        var money = opts.money || function (v) { return String(v); };
        var state = DAY_STATUS[d.status] || { cls: 'is-closed', text: d.status || '-' };
        var date = parseDay(d.date);
        var dayText = date ? date.toLocaleDateString('tr-TR', { day: 'numeric', month: 'long', year: 'numeric' }) : String(d.date || '');
        var weekday = date ? date.toLocaleDateString('tr-TR', { weekday: 'long' }) : '';
        var price = Number(d.price);
        var actions = dayActions(d, opts);

        var facts = '';
        if (d.status === 'blocked') {
            facts += '<div class="rp-wide"><dt>Durum</dt><dd>' + esc(blockedText(d.blockedSource)) + '</dd></div>';
        }
        if (d.guest && d.status !== 'available') {
            facts += '<div><dt>Misafir</dt><dd>' + esc(d.guest) + '</dd></div>';
            if (d.nights) facts += '<div><dt>Süre</dt><dd>' + esc(d.nights) + ' gece</dd></div>';
        }

        var warning = d.status === 'blocked' && d.blockedSource === 'Booking'
            ? '<p class="rp-warning" role="note"><i class="bi bi-exclamation-circle" aria-hidden="true"></i> Rezervasyon detayı henüz girilmemiş.</p>'
            : '';

        return '<div class="rp rp-day' + (actions.length ? '' : ' rp-plain') + '" data-day-status="' + esc(d.status) + '">' +
            '<div class="rp-head">' +
                (d.roomCode ? '<span class="rp-room" title="' + esc(d.roomName) + '">' + esc(d.roomCode) + '</span>' : '') +
                '<div class="rp-head-main">' +
                    '<h2 class="rp-guest" id="resPreviewTitle">' + esc(d.roomName) + '</h2>' +
                    '<div class="rp-badges"><span class="status-badge ' + esc(state.cls) + '">' + esc(state.text) + '</span></div>' +
                '</div>' +
            '</div>' +
            warning +
            '<div class="rp-stay">' +
                '<div class="rp-date"><span class="rp-date-label">Tarih</span><strong>' + esc(dayText) + '</strong>' +
                    '<small>' + esc(weekday) + '</small></div>' +
                '<span aria-hidden="true"></span>' +
                '<div class="rp-date is-end"><span class="rp-date-label">Gecelik fiyat</span>' +
                    '<strong>₺' + esc(isFinite(price) ? money(price) : '-') + '</strong>' +
                    '<small>' + (d.season ? '<i class="bi bi-tag" aria-hidden="true"></i> ' + esc(d.season) : 'Standart fiyat') + '</small></div>' +
            '</div>' +
            (facts ? '<dl class="rp-facts">' + facts + '</dl>' : '') +
            (actions.length ? '<div class="rp-actions is-wrap" data-sheet-actions>' + actions.map(actionHtml).join('') + '</div>' : '') +
            '</div>';
    }

    // Sunucudan rezervasyon bilgisi gelirken (Bugün önizlemesiyle aynı iskelet).
    function loading() {
        return '<div class="rp rp-loading" aria-busy="true">' +
            '<p class="visually-hidden">Rezervasyon bilgisi yükleniyor…</p>' +
            '<div class="rp-skel rp-skel-head"></div><div class="rp-skel rp-skel-stay"></div>' +
            '<div class="rp-skel rp-skel-line"></div><div class="rp-skel rp-skel-line short"></div>' +
            '<div class="rp-skel rp-skel-btn"></div></div>';
    }

    // Hata: Türkçe mesaj ve rezervasyonun detay sayfası (pencere boş kalmaz).
    function failed(message, reservationId) {
        var id = Number(reservationId);
        return '<div class="rp rp-failed">' +
            '<p class="rp-warning" role="alert" id="resPreviewTitle"><i class="bi bi-exclamation-triangle" aria-hidden="true"></i> ' + esc(message) + '</p>' +
            (id > 0 ? '<a class="btn rp-btn rp-btn-secondary" href="/Admin/ReservationManagement/Detail/' + id + '" target="_blank" rel="noopener">' +
                '<i class="bi bi-eye" aria-hidden="true"></i> Rezervasyonu Gör</a>' : '') +
            '</div>';
    }

    var api = {
        esc: esc,
        isSafeUrl: isSafeUrl,
        safeUrl: safeUrl,
        blockedText: blockedText,
        dayActions: dayActions,
        renderDay: renderDay,
        loading: loading,
        failed: failed,
        bookingExtranetUrl: bookingExtranetUrl
    };

    if (typeof module === 'object' && module.exports) module.exports = api;
    else root.AdminCalendarSheet = api;
})(typeof window !== 'undefined' ? window : this);

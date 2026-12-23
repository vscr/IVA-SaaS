// ===== PMS — Room/Details sayfa scripti =====
// 15.11.2026 (docs/GUEST_ROOM_CARDS.md §6): galeri ortak modülde (wwwroot/js/room-gallery.js, sihirbaz penceresiyle aynı);
// sağ sütunda TEK rezervasyon kutusu: fiyat → takvim → kişi → seçilen tarihler/gece/toplam → iptal koşulu → "Rezervasyona geç".
// Tutar ve koşul burada HESAPLANMAZ: /Room/StayQuote (ReservationService.QuoteAsync, sihirbaz ve kayıtla aynı hesap).
// Telefonda kutunun düğmesi ekrandan çıkınca ince alt çubuk belirir. Saf kurallar window.RoomBooking'de
// (node testleri: IVA.HotelManagement.Tests/js/room-details.test.js).
(function () {
    'use strict';

    // ===== SAF KURALLAR (sayfasız denenebilir) =====
    var Booking = {
        // Sihirbaza giden adres: oda + (seçiliyse) tarihler + kişi + çocuk + (hepsi seçiliyse) yaşlar. Sihirbaz bu
        // parametrelerle aynı odayı, tarihleri ve toplamı gösterir (ReservationController.Create).
        href: function (base, s) {
            var p = [];
            if (s.checkIn && s.checkOut) p.push('checkIn=' + s.checkIn, 'checkOut=' + s.checkOut);
            if (s.adults) p.push('guests=' + s.adults);
            if (s.children > 0) {
                p.push('children=' + s.children);
                if (Booking.agesComplete(s)) p.push('childAges=' + s.childAges.join(','));
            }
            return base + (p.length ? (base.indexOf('?') >= 0 ? '&' : '?') + p.join('&') : '');
        },
        agesComplete: function (s) {
            if (!(s.children > 0)) return true;
            var ages = s.childAges || [];
            return ages.length === s.children && ages.every(function (a) { return a !== '' && a !== null && a !== undefined && !isNaN(a); });
        },
        // /Room/StayQuote sorgusu: kutunun kişi seçimiyle (çocuk varsa yaşlarla); yaş eksikse sorulmaz (null).
        quoteQuery: function (roomId, s) {
            if (!s.checkIn || !s.checkOut || !Booking.agesComplete(s)) return null;
            var q = '?roomId=' + encodeURIComponent(roomId) + '&checkIn=' + s.checkIn + '&checkOut=' + s.checkOut + '&guests=' + s.adults;
            if (s.children > 0) q += '&children=' + s.children + '&childAges=' + encodeURIComponent(s.childAges.join(','));
            return q;
        },
        clamp: function (value, min, max) { return Math.max(min, Math.min(max, value)); },
        fill: function (template) {
            var args = Array.prototype.slice.call(arguments, 1);
            return String(template || '').replace(/\{(\d+)\}/g, function (_, i) { return args[i] !== undefined ? args[i] : ''; });
        },
        // Kutudaki toplam satırı (tutar sunucudan): "2 yetişkin için toplam ₺3.000" / "2 yetişkin + 1 çocuk için toplam …".
        totalText: function (S, adults, children, money) {
            return children > 0 ? Booking.fill(S.stayTotalChildren, adults, children, money) : Booking.fill(S.stayTotal, adults, money);
        },
        // Alt çubuk: kutunun düğmesi ekranın üstünden çıkmışsa (misafir aşağı kaydırdı) görünür.
        barVisible: function (rect) { return !!rect && rect.bottom < 0; }
    };
    window.RoomBooking = Booking;
    if (typeof document === 'undefined' || !document.getElementById) return;

    var cfg = window.RoomDetailsConfig || {};
    var currentLang = cfg.currentLang || 'tr';
    var roomId = cfg.roomId;
    var currencySymbol = cfg.currencySymbol || '₺';
    var S = cfg.dateStrings || {};
    var prefill = cfg.bookingPrefill || {};
    var g = cfg.guests || {};

    // Kutunun durumu: tarihler (ISO) ve kişiler. Toplam sunucudan gelir.
    // Adresteki tarihler takvim doğrulayana kadar bağlantıda kalır (doğrulanamazsa temizlenir).
    var sel = {
        checkIn: prefill.checkIn && prefill.checkOut ? prefill.checkIn : null,
        checkOut: prefill.checkIn && prefill.checkOut ? prefill.checkOut : null,
        adults: g.adults || 1, children: g.children || 0,
        childAges: (g.childAges || []).slice()
    };

    const todayDate = new Date();
    todayDate.setHours(0, 0, 0, 0);
    const locale = { 'tr': 'tr', 'en': 'default', 'ar': 'ar' };

    // ===== TAKVİM (Flatpickr) =====
    let availabilityData = {}; // "yyyy-mm-dd" -> { status, price, isSeasonal, seasonName }
    let fpInstance = null;

    function dateKey(y, m, d) {
        return `${y}-${String(m).padStart(2, '0')}-${String(d).padStart(2, '0')}`;
    }

    async function fetchAvailability(year, month) {
        const maxAttempts = 3;
        for (let attempt = 1; attempt <= maxAttempts; attempt++) {
            try {
                const resp = await fetch(`/Room/Availability?roomId=${roomId}&year=${year}&month=${month}`);
                if (!resp.ok) throw new Error('HTTP ' + resp.status);
                return await resp.json();
            } catch (err) {
                console.warn(`Takvim yükleme denemesi ${attempt}/${maxAttempts} başarısız:`, err);
                if (attempt < maxAttempts) await new Promise(r => setTimeout(r, attempt * 400));
                else return null;
            }
        }
    }

    // 26.09.2026: Aylar biriktirilir (sıfırlanmaz) — iki aya yayılan seçili aralığın gecelerini doğrulayabilmek için.
    const loadedMonths = new Set();

    async function loadMonthData(year, month) {
        const data = await fetchAvailability(year, month);
        if (data && data.days) {
            for (const day of data.days) {
                const dateObj = new Date(day.date);
                availabilityData[dateKey(dateObj.getFullYear(), dateObj.getMonth() + 1, dateObj.getDate())] = day;
            }
            loadedMonths.add(year + '-' + month);
        }
    }

    async function loadAndRenderMonth(year, month) {
        await loadMonthData(year, month);
        if (fpInstance) fpInstance.redraw();
    }

    function decorateDay(dayElem, dateObj) {
        const key = dateKey(dateObj.getFullYear(), dateObj.getMonth() + 1, dateObj.getDate());
        const day = availabilityData[key];
        dayElem.querySelectorAll('.cal-day-price, .cal-seasonal-dot').forEach(el => el.remove());
        dayElem.classList.remove('cal-available', 'cal-reserved', 'cal-blocked', 'cal-past');

        const cmpDate = new Date(dateObj);
        cmpDate.setHours(0, 0, 0, 0);
        const isPast = cmpDate < todayDate;
        if (!day) {
            if (isPast) dayElem.classList.add('cal-past');
            return;
        }
        if (isPast) dayElem.classList.add('cal-past');
        else if (day.status === 'available' || day.status === 'checkout') dayElem.classList.add('cal-available');
        else if (day.status === 'blocked') dayElem.classList.add('cal-blocked');
        else dayElem.classList.add('cal-reserved');

        if (!isPast) {
            const priceEl = document.createElement('span');
            priceEl.className = 'cal-day-price';
            priceEl.textContent = currencySymbol + window.MoneyFormat.display(day.price);
            dayElem.appendChild(priceEl);
            if (day.isSeasonal) {
                const dot = document.createElement('span');
                dot.className = 'cal-seasonal-dot';
                if (day.seasonName) dot.title = day.seasonName;
                dayElem.appendChild(dot);
            }
        }
    }

    // ===== TARİH SEÇİMİ =====
    // Takvimden giriş–çıkış aralığı seçilir; aralıktaki her gece müsaitse seçim kutuya ve bağlantıya yazılır. Çıkış
    // günü dolu bir güne denk gelebilir (o sabah çıkılır), bu yüzden günler kilitlenmez, seçim doğrulanır. Sunucu
    // rezervasyonda müsaitliği yeniden denetler.
    var bookBtn = document.getElementById('bookNowBtn');
    var barBtn = document.getElementById('roomBarBtn');
    var barTotal = document.getElementById('roomBarTotal');
    var selectionBox = document.getElementById('roomDateSelection');
    var selectionText = selectionBox ? selectionBox.querySelector('.room-date-selection-text') : null;
    var clearBtn = document.getElementById('roomDateClear');
    var stayTotalEl = document.getElementById('roomStayTotal');
    var policyLines = document.querySelector('#roomPolicyNote .room-policy-lines');
    var generalPolicy = policyLines ? (policyLines.dataset.generalPolicy || '') : '';

    function iso(d) { return dateKey(d.getFullYear(), d.getMonth() + 1, d.getDate()); }

    function nightFree(d) {
        var day = availabilityData[iso(d)];
        // Veri alınamadıysa (ağ hatası) engellenmez; sunucu rezervasyonda yeniden denetler.
        return !day || day.status === 'available' || day.status === 'checkout';
    }

    async function ensureMonths(start, end) {
        var jobs = [];
        for (var m = new Date(start.getFullYear(), start.getMonth(), 1); m < end; m.setMonth(m.getMonth() + 1)) {
            var y = m.getFullYear(), mo = m.getMonth() + 1;
            if (!loadedMonths.has(y + '-' + mo)) jobs.push(loadMonthData(y, mo));
        }
        await Promise.all(jobs);
    }

    function rangeFree(start, end) {
        for (var d = new Date(start); d < end; d.setDate(d.getDate() + 1)) {
            if (!nightFree(d)) return false;
        }
        return true;
    }

    function updateBookingLinks() {
        [bookBtn, barBtn].forEach(function (a) {
            if (a && bookBtn) a.href = Booking.href(bookBtn.dataset.baseHref, sel);
        });
    }

    function showSelection(text, isError) {
        if (!selectionText) return;
        selectionText.textContent = text;
        selectionBox.classList.toggle('is-error', !!isError);
    }

    function formatDay(d) {
        return d.toLocaleDateString(currentLang === 'ar' ? 'ar-u-ca-gregory' : currentLang, { day: 'numeric', month: 'short' });
    }

    function formatMoney(amount) {
        return currencySymbol + window.MoneyFormat.display(amount);
    }

    function renderPolicy(text) {
        if (!policyLines) return;
        policyLines.textContent = '';
        String(text || '').split('\n').filter(function (l) { return l.trim(); }).forEach(function (l) {
            var span = document.createElement('span');
            span.className = 'd-block';
            span.textContent = l.trim();
            policyLines.appendChild(span);
        });
    }

    function showStayTotal(text, amount) {
        if (stayTotalEl) {
            stayTotalEl.textContent = text || '';
            stayTotalEl.hidden = !text;
            if (amount === undefined || amount === null) stayTotalEl.removeAttribute('data-stay-total');
            else stayTotalEl.setAttribute('data-stay-total', String(amount));
        }
    }

    function showBarTotal(nights, total) {
        if (!barTotal) return;
        barTotal.textContent = nights ? nights + ' ' + (S.nightUnit || '') + ' · ' + formatMoney(total) : (cfg.nightPrice || '');
    }

    function resetStay() {
        showStayTotal('');
        showBarTotal(0);
        renderPolicy(generalPolicy);
    }

    var quoteSeq = 0;
    var currentRange = null; // { start, end, nights } — doğrulanmış seçim

    async function loadStayQuote(keepShown) {
        var seq = ++quoteSeq;
        if (!currentRange || !cfg.stayQuoteUrl) { resetStay(); return; }
        var q = Booking.quoteQuery(roomId, sel);
        if (!q) {
            // Çocuk yaşı seçilmeden tutar sorulmaz (kayıttaki kural); sihirbaz da yaşları ister.
            showStayTotal(S.agesRequired || '');
            showBarTotal(0);
            renderPolicy(generalPolicy);
            return;
        }
        if (!keepShown) showStayTotal(S.quoting || '');
        try {
            var resp = await fetch(cfg.stayQuoteUrl + q, { headers: { 'Accept': 'application/json' } });
            if (!resp.ok) throw new Error('HTTP ' + resp.status);
            var data = await resp.json();
            if (seq !== quoteSeq) return;
            if (!data.success) {
                // Kalış kuralı vb.: sunucunun mesajı; koşul genel kurala döner (tarihe bağlı söz verilmez).
                showStayTotal('');
                showBarTotal(0);
                renderPolicy(generalPolicy);
                if (data.error) showSelection(data.error, true);
                return;
            }
            showStayTotal(Booking.totalText(S, data.guestCount, data.childCount || 0, formatMoney(data.total)), data.total);
            showBarTotal(data.nights, data.total);
            renderPolicy(data.policyText || generalPolicy);
        } catch (err) {
            if (seq !== quoteSeq) return;
            console.warn('Konaklama tutarı alınamadı:', err);
            resetStay();
        }
    }

    var rangeCheckSeq = 0;

    async function onRangeChange(selectedDates, initial) {
        var seq = ++rangeCheckSeq;
        if (selectedDates.length < 2) {
            currentRange = null;
            sel.checkIn = sel.checkOut = null;
            quoteSeq++;
            resetStay();
            updateBookingLinks();
            showSelection(selectedDates.length === 1 ? (S.pickCheckout || '') : (S.hint || ''), false);
            if (clearBtn) clearBtn.hidden = selectedDates.length === 0;
            return;
        }
        var start = selectedDates[0], end = selectedDates[1];
        await ensureMonths(start, end);
        if (seq !== rangeCheckSeq) return;   // bu arada yeni bir seçim yapıldı
        if (end <= start || !rangeFree(start, end)) {
            fpInstance.clear();
            currentRange = null;
            sel.checkIn = sel.checkOut = null;
            quoteSeq++;
            resetStay();
            updateBookingLinks();
            showSelection(S.unavailable || '', true);
            if (clearBtn) clearBtn.hidden = true;
            return;
        }
        var nights = Math.round((end - start) / 86400000);
        currentRange = { start: start, end: end, nights: nights };
        sel.checkIn = iso(start);
        sel.checkOut = iso(end);
        updateBookingLinks();
        showSelection(formatDay(start) + ' – ' + formatDay(end) + ' · ' + nights + ' ' + (S.nightUnit || ''), false);
        if (clearBtn) clearBtn.hidden = false;
        // Adreste tarihle gelindiyse sunucu ilk tutarı zaten bastı: doğrulanırken "güncelleniyor" yazısı görünmez.
        loadStayQuote(initial && stayTotalEl && stayTotalEl.hasAttribute('data-stay-total'));
    }

    if (clearBtn) clearBtn.addEventListener('click', function () { if (fpInstance) fpInstance.clear(); });

    function initCalendar() {
        const container = document.getElementById('availabilityCalendar');
        if (!container || typeof flatpickr === 'undefined') return;

        fpInstance = flatpickr(container, {
            inline: true,
            locale: locale[currentLang] || 'tr',
            mode: 'range',
            minDate: 'today',
            defaultDate: prefill.checkIn && prefill.checkOut ? [prefill.checkIn, prefill.checkOut] : null,
            clickOpens: false,
            onChange: function (dates) { onRangeChange(dates, false); },
            disableMobile: true,
            monthSelectorType: 'static',
            onDayCreate: function (dObj, dStr, fp, dayElem) { decorateDay(dayElem, dayElem.dateObj); },
            onMonthChange: function (selectedDates, dateStr, fp) { loadAndRenderMonth(fp.currentYear, fp.currentMonth + 1); },
            onYearChange: function (selectedDates, dateStr, fp) { loadAndRenderMonth(fp.currentYear, fp.currentMonth + 1); }
        });

        // Adreste tarihle gelindiyse takvim o ayda açılır; seçim, müsaitlik yüklenince doğrulanır
        // (defaultDate onChange tetiklemez).
        loadAndRenderMonth(fpInstance.currentYear, fpInstance.currentMonth + 1).then(function () {
            if (fpInstance.selectedDates.length === 2) onRangeChange(fpInstance.selectedDates, true);
        });
    }

    // ===== KİŞİ SEÇİMİ =====
    // Sınırlar sunucudan (oda kapasitesi, odanın ve otelin çocuk sınırı — sihirbazla aynı). Çocuk varsa her çocuk için
    // yaş seçici (child-ages.js, sihirbazla aynı bileşen); yaş eksikse tutar sorulmaz, bağlantı yaşları taşımaz.
    var agesBox = document.getElementById('roomChildAges');

    function readAges() {
        if (!agesBox || !window.ChildAges) return [];
        return window.ChildAges.read(agesBox, true).map(function (a) { return a === '' ? '' : Number(a); });
    }

    function renderAges() {
        if (!agesBox || !window.ChildAges || !cfg.childAges) return;
        window.ChildAges.render(agesBox, sel.children, cfg.childAges, sel.childAges, function () {
            sel.childAges = readAges();
            onGuestsChanged();
        }, { name: 'roomChildAge', required: false, wrapClass: 'rbb-age-field', labelClass: 'rbb-age-label', selectClass: 'form-select form-select-sm' });
        sel.childAges = readAges();
    }

    function renderCounters() {
        var a = document.getElementById('roomAdultsValue');
        var c = document.getElementById('roomChildrenValue');
        if (a) a.textContent = sel.adults;
        if (c) c.textContent = sel.children;
        document.querySelectorAll('[data-room-counter]').forEach(function (b) {
            var kind = b.getAttribute('data-room-counter'), delta = parseInt(b.getAttribute('data-delta'), 10);
            var value = kind === 'adults' ? sel.adults : sel.children;
            var min = kind === 'adults' ? 1 : 0, max = kind === 'adults' ? (g.maxAdults || 1) : (g.maxChildren || 0);
            b.disabled = delta < 0 ? value <= min : value >= max;
        });
    }

    function onGuestsChanged() {
        updateBookingLinks();
        if (currentRange) loadStayQuote(false);
    }

    document.querySelectorAll('[data-room-counter]').forEach(function (b) {
        b.addEventListener('click', function () {
            var kind = b.getAttribute('data-room-counter'), delta = parseInt(b.getAttribute('data-delta'), 10);
            if (kind === 'adults') sel.adults = Booking.clamp(sel.adults + delta, 1, g.maxAdults || 1);
            else {
                sel.children = Booking.clamp(sel.children + delta, 0, g.maxChildren || 0);
                renderAges();
            }
            renderCounters();
            onGuestsChanged();
        });
    });

    // ===== TELEFON ALT ÇUBUĞU =====
    // Kutunun düğmesi ekranın üstünden çıkınca belirir; masaüstünde CSS gizler. Gizliyken odaklanamaz (visibility).
    function initBar() {
        var bar = document.getElementById('roomBookBar');
        if (!bar || !bookBtn) return;
        document.body.classList.add('has-room-book-bar');
        function set(visible) { bar.classList.toggle('is-visible', visible); }
        if ('IntersectionObserver' in window) {
            new IntersectionObserver(function (entries) {
                entries.forEach(function (e) { set(!e.isIntersecting && Booking.barVisible(e.boundingClientRect)); });
            }).observe(bookBtn);
        } else {
            var tick = false;
            window.addEventListener('scroll', function () {
                if (tick) return;
                tick = true;
                window.requestAnimationFrame(function () { tick = false; set(Booking.barVisible(bookBtn.getBoundingClientRect())); });
            }, { passive: true });
        }
    }

    // ===== GALERİ (ortak modül) =====
    function initGallery() {
        var root = document.querySelector('[data-rg]');
        var gal = cfg.gallery || {};
        if (root && window.RoomGallery && gal.items && gal.items.length)
            window.RoomGallery.mount(root, gal.items, { strings: gal.strings, name: cfg.roomName });
    }

    function init() {
        renderAges();
        renderCounters();
        updateBookingLinks();
        initCalendar();
        initBar();
        initGallery();
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
    else init();
})();

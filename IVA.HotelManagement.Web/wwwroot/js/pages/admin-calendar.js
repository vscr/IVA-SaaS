// ===== Admin/Calendar/Index — Heritage admin-calendar.js (tasarım T3j) =====
// Tablo (oda × gün, kayan tarih aralığı; telefonda varsayılan) / kart (oda başına ay) düzeni, oda filtresi, gün bilgi
// penceresi (26.11.2026: Bugün önizlemesiyle aynı görünüm; admin-calendar-sheet.js), hızlı rezervasyon ve düzenleme,
// toplu satışa aç / kapat. 26.11.2026: "Gün listesi" düzeni kaldırıldı. SaaS farkları:
//  - Sunucudan gelen her değer HTML'e eklenmeden kaçırılır (esc/Number; gün penceresinde esc/safeUrl; misafir adları misafir formundan gelir).
//  - Ön büro (Staff) yalnız görür (sunucu da aynı kuralı uygular: StaffAccess).
//  - PanelDialog ve tahsilat penceresi yok: tarayıcı onayı/uyarısı; tahsilat rezervasyon detayındaki Tahsilatlar bölümünde.
//  - Kalış kuralı uyarısı kodu "StayRule". 16.11.2026: "Günlük Konaklama Durumu" bölümü Bugün sayfasına taşındı
//    (giriş/çıkış, WhatsApp, tahsilat: js/pages/admin-dashboard-daily.js, aynı /Admin/Calendar/UpdateDailyStatus).
(function () {
    'use strict';

    var cfg = window.AdminCalendarConfig || {};
    var staffOnly = !!cfg.staffOnly;

    var quickEditLegacyAges = false;
    var quickEditOriginalChildren = 0;

    function renderCalendarChildAges(prefix, values) {
        var count = parseInt(document.getElementById(prefix + '_childCount').value, 10) || 0;
        var legacyUnchanged = prefix === 'qe' && quickEditLegacyAges && count === quickEditOriginalChildren;
        window.ChildAges.render(document.getElementById(prefix + '_childAges'), count,
            window.ChildAgesConfig, values, null,
            { wrapClass: 'col-6 col-md-3', required: !legacyUnchanged });
    }

    function calendarChildAges(prefix, errorBox) {
        var area = document.getElementById(prefix + '_childAges');
        var ages = window.ChildAges.read(area);
        var count = parseInt(document.getElementById(prefix + '_childCount').value, 10) || 0;
        if (ages === null && prefix === 'qe' && quickEditLegacyAges && count === quickEditOriginalChildren &&
            Array.from(area.querySelectorAll('select[data-child-age]')).every(select => select.value === ''))
            return [];
        if (ages === null || ages.length !== count) {
            errorBox.textContent = 'Her çocuğun yaşını seçin.';
            errorBox.style.display = 'block';
            return null;
        }
        return ages;
    }

    ['qr', 'qe'].forEach(prefix => {
        document.getElementById(prefix + '_childCount').addEventListener('change', () => renderCalendarChildAges(prefix));
    });

    // Server values can carry user input (guest names come from the public booking form), so every value is escaped
    // before it is concatenated into HTML: esc() for text and attribute values, Number() for ids. The day sheet
    // (admin-calendar-sheet.js) escapes its own values and its buttons carry no cell values (data-sheet-action).
    function esc(value) {
        return String(value == null ? '' : value)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    var calYear = cfg.year;
    var calMonth = cfg.month;
    var today = new Date();
    today.setHours(0, 0, 0, 0);

    var weekDays = ['Pzt', 'Sal', 'Çar', 'Per', 'Cum', 'Cmt', 'Paz'];

    function formatDateParam(date) {
        return date.getFullYear() + '-' +
            String(date.getMonth() + 1).padStart(2, '0') + '-' +
            String(date.getDate()).padStart(2, '0');
    }

    // ===== TABLO DÜZENİ: KAYAN TARİH ARALIĞI (25.09.2026) =====
    // Tablo artık ay sınırına bağlı değil: merkez günün iki yanında TBL_HALF gün gösterilir
    // (açılışta merkez = bugün). Oklar aralığı TBL_STEP gün kaydırır, sayfa yenilenmez.
    // Aralık iki aya taşabildiği için ilgili aylar ayrı ayrı çekilip birleştirilir; aylar
    // önbellekte tutulur, veri değiştiren her işlem loadCalendar() ile önbelleği boşaltır.
    var TBL_HALF = 15;
    var TBL_STEP = 7;
    var OCCUPIED_STATUSES = ['occupied', 'checkin', 'checkin-checkout', 'blocked']; // sunucudaki doluluk sayımıyla aynı

    var monthCache = {};
    var viewSeq = 0;
    var tblCenter = (calYear === today.getFullYear() && calMonth === today.getMonth() + 1)
        ? new Date(today)
        : new Date(calYear, calMonth - 1, 15);

    function addDays(date, n) {
        var d = new Date(date);
        d.setDate(d.getDate() + n);
        return d;
    }

    function dayKey(date) {
        return formatDateParam(date);
    }

    function fetchMonth(year, month) {
        var key = year + '-' + month;
        if (!monthCache[key]) {
            monthCache[key] = fetch(`/Admin/Calendar/GetMonthData?year=${year}&month=${month}`)
                .then(function (resp) {
                    if (!resp.ok) throw new Error('HTTP ' + resp.status);
                    return resp.json();
                })
                .catch(function (err) {
                    delete monthCache[key];
                    throw err;
                });
        }
        return monthCache[key];
    }

    function formatRangeTitle(start, end) {
        var dm = { day: 'numeric', month: 'long' };
        var dmy = { day: 'numeric', month: 'long', year: 'numeric' };
        return start.getFullYear() === end.getFullYear()
            ? `${start.toLocaleDateString('tr-TR', dm)} – ${end.toLocaleDateString('tr-TR', dmy)}`
            : `${start.toLocaleDateString('tr-TR', dmy)} – ${end.toLocaleDateString('tr-TR', dmy)}`;
    }

    async function fetchRange(center) {
        var start = addDays(center, -TBL_HALF);
        var end = addDays(center, TBL_HALF);

        var months = [];
        for (var cur = new Date(start.getFullYear(), start.getMonth(), 1); cur <= end; cur.setMonth(cur.getMonth() + 1)) {
            months.push([cur.getFullYear(), cur.getMonth() + 1]);
        }
        var parts = await Promise.all(months.map(function (p) { return fetchMonth(p[0], p[1]); }));

        var dates = [];
        for (var i = 0; i <= TBL_HALF * 2; i++) dates.push(addDays(start, i));

        // Günler tarihe göre eşlenir; bir ayda eksik gün olsa bile sütunlar kaymaz.
        var rooms = parts[0].rooms.map(function (room) {
            var byDate = {};
            parts.forEach(function (part) {
                var r = part.rooms.find(function (x) { return x.roomId === room.roomId; });
                if (r) r.days.forEach(function (d) { byDate[d.date.substring(0, 10)] = d; });
            });
            var days = dates.map(function (dt) { return byDate[dayKey(dt)] || null; });
            var known = days.filter(Boolean);
            var occupied = known.filter(function (d) { return OCCUPIED_STATUSES.indexOf(d.status) >= 0; }).length;
            return Object.assign({}, room, {
                days: days,
                // Aralığın hemen dışındaki günler (çekilen ayda varsa): şeridin kenardan taşıp taşmadığını bilmek için.
                prevDay: byDate[dayKey(addDays(start, -1))] || null,
                nextDay: byDate[dayKey(addDays(end, 1))] || null,
                occupiedDays: occupied,
                totalDays: known.length,
                occupancyRate: known.length ? Math.round(occupied / known.length * 1000) / 10 : 0
            });
        });

        var overall = rooms.length
            ? Math.round(rooms.reduce(function (s, r) { return s + r.occupancyRate; }, 0) / rooms.length * 10) / 10
            : 0;

        return {
            kind: 'range',
            title: formatRangeTitle(start, end),
            dates: dates,
            rooms: rooms,
            overallOccupancyRate: overall
        };
    }

    // Tablo merkezi değişince kart düzeninin ayı da ona uyar (düzen değiştirince aynı yer görünür).
    function syncMonthFromCenter() {
        calYear = tblCenter.getFullYear();
        calMonth = tblCenter.getMonth() + 1;
    }

    function updateUrl() {
        const url = new URL(window.location);
        url.searchParams.set('year', calYear);
        url.searchParams.set('month', calMonth);
        window.history.replaceState({}, '', url);
    }

    // 03.10.2026: gün okları 1, hafta okları TBL_STEP gün kaydırır.
    function shiftTableRange(direction, days) {
        tblCenter = addDays(tblCenter, direction * (days || TBL_STEP));
        syncMonthFromCenter();
        updateUrl();
        loadView();
    }

    // ===== TAKVİM YÜKLE =====
    // Veri değiştiren işlemler bunu çağırır: önbelleği boşaltıp görünümü tazeler.
    function loadCalendar() {
        monthCache = {};
        return loadView();
    }

    async function loadView() {
        var seq = ++viewSeq;
        var container = document.getElementById('calendarContainer');

        // İlk yüklemede spinner; sonrakilerde mevcut takvim yerinde kalır (gezinirken titremesin).
        if (!lastData) {
            container.innerHTML = `
                <div class="text-center py-5">
                    <div class="spinner-border text-primary" role="status"></div>
                </div>`;
        } else {
            container.classList.add('is-loading');
        }

        try {
            var layout = currentLayout();
            var data = layout === 'table'
                ? await fetchRange(tblCenter)
                : Object.assign({ kind: 'month' }, await fetchMonth(calYear, calMonth));
            if (seq !== viewSeq) return;   // bu arada yeni bir gezinme başladı
            renderCalendar(data);
        } catch (err) {
            if (seq !== viewSeq) return;
            lastData = null;
            container.innerHTML = '<div class="alert alert-danger">Takvim yüklenirken hata oluştu.</div>';
        } finally {
            if (seq === viewSeq) container.classList.remove('is-loading');
        }
    }

    // ===== DÜZEN VE ODA FİLTRESİ =====
    // 24.09.2026: 14 odalı otelde 14 ay kartı alt alta basılıyordu. Tablo düzeni (satır = oda,
    // sütun = gün) ve oda filtresi eklendi. Tercihler tarayıcıda saklanır; saklama başarısız
    // olursa (gizli sekme, kapalı site verisi) varsayılanlarla devam edilir.
    var LAYOUT_KEY = 'pms_cal_layout';
    var HIDDEN_KEY = 'pms_cal_hidden_rooms';

    function readStored(key) {
        try { return window.localStorage.getItem(key); } catch (e) { return null; }
    }
    function writeStored(key, value) {
        try { window.localStorage.setItem(key, value); } catch (e) { /* önemsiz */ }
    }

    // Yalnız tablo ve kart düzeni var (26.11.2026: gün listesi kaldırıldı). Tarayıcıda kalmış eski 'list' ya da tanınmayan
    // bir değer yok sayılır: sayfa varsayılan düzenle açılır.
    var LAYOUTS = ['table', 'cards'];
    function readLayout(key) {
        var value = readStored(key);
        return LAYOUTS.indexOf(value) >= 0 ? value : null;
    }

    var calLayout = readLayout(LAYOUT_KEY);          // null → oda sayısına göre seçilir
    var hiddenRoomIds = new Set((readStored(HIDDEN_KEY) || '').split(',').filter(Boolean).map(Number));
    var lastData = null;

    // Telefonda (< 768 px) seçim ayrı saklanır, masaüstü tercihi değişmez. 26.11.2026: telefonda varsayılan tablo
    // (kullanıcı kararı); tablo kendi kutusunda yatay kayar, sayfa kaymaz.
    var PHONE_LAYOUT_KEY = 'pms_cal_layout_phone';
    var phoneQuery = window.matchMedia ? window.matchMedia('(max-width: 767.98px)') : null;
    var phoneLayout = readLayout(PHONE_LAYOUT_KEY);
    function isPhone() { return !!(phoneQuery && phoneQuery.matches); }

    // Kullanıcı seçim yapmadıysa: telefonda tablo; masaüstünde az odada kart, çok odada tablo.
    function currentLayout() {
        if (isPhone()) return phoneLayout || 'table';
        return calLayout || ((cfg.roomCount || 0) > 6 ? 'table' : 'cards');
    }

    function setCalendarLayout(layout) {
        if (LAYOUTS.indexOf(layout) < 0) return;
        var from = currentLayout();
        // Karttan tabloya geçerken: kartta bu ay açıksa tablo bugünü ortalar; başka bir aya
        // gidildiyse o ayın ortasından açılır.
        if (layout === 'table' && from !== 'table') {
            if (calYear === today.getFullYear() && calMonth === today.getMonth() + 1) {
                tblCenter = new Date(today);
            } else if (tblCenter.getFullYear() !== calYear || tblCenter.getMonth() + 1 !== calMonth) {
                tblCenter = new Date(calYear, calMonth - 1, 15);
            }
        }
        if (isPhone()) {
            phoneLayout = layout;
            writeStored(PHONE_LAYOUT_KEY, layout);
        } else {
            calLayout = layout;
            writeStored(LAYOUT_KEY, layout);
        }
        updateUrl();
        loadView();
    }

    // Telefon/masaüstü sınırı geçilince (döndürme, pencere) varsayılan düzen değişebilir.
    if (phoneQuery) {
        var onPhoneChange = function () { if (lastData) loadView(); };
        if (phoneQuery.addEventListener) phoneQuery.addEventListener('change', onPhoneChange);
        else if (phoneQuery.addListener) phoneQuery.addListener(onPhoneChange);
    }

    function toggleRoomFilter(roomId, visible) {
        if (visible) hiddenRoomIds.delete(roomId); else hiddenRoomIds.add(roomId);
        writeStored(HIDDEN_KEY, Array.from(hiddenRoomIds).join(','));
        if (lastData) renderCalendar(lastData);
    }

    function selectAllRooms(visible) {
        hiddenRoomIds = new Set();
        if (!visible && lastData) lastData.rooms.forEach(r => hiddenRoomIds.add(r.roomId));
        writeStored(HIDDEN_KEY, Array.from(hiddenRoomIds).join(','));
        if (lastData) renderCalendar(lastData);
    }

    function renderRoomFilter(data) {
        var list = document.getElementById('roomFilterList');
        var label = document.getElementById('roomFilterLabel');
        if (!list || !label) return;

        list.innerHTML = data.rooms.map(room => `
            <div class="form-check">
                <input class="form-check-input" type="checkbox" id="roomFilter_${Number(room.roomId)}"
                       ${hiddenRoomIds.has(room.roomId) ? '' : 'checked'}
                       onchange="toggleRoomFilter(${Number(room.roomId)}, this.checked)">
                <label class="form-check-label small" for="roomFilter_${Number(room.roomId)}">
                    ${esc(room.roomName)} <span class="text-muted">(${esc(room.roomCode)})</span>
                </label>
            </div>`).join('');

        var shown = data.rooms.length - data.rooms.filter(r => hiddenRoomIds.has(r.roomId)).length;
        label.textContent = shown === data.rooms.length
            ? 'Tüm odalar'
            : `${shown}/${data.rooms.length} oda`;
    }

    // Gün hücresinin ortak verisi — iki düzen de aynı data-* alanlarını ve tıklama
    // davranışını kullanır, böylece gün detayı/hızlı rezervasyon akışı değişmez.
    function dayCellData(room, day) {
        var dateObj = new Date(day.date);
        dateObj.setHours(0, 0, 0, 0);

        var isPast = dateObj < today;
        var isToday = dateObj.getTime() === today.getTime();

        var cls = isPast
            ? `${day.status === 'checkout' ? 'available' : day.status} past`
            : (day.status === 'checkout' ? 'available' : day.status);
        if (isToday) cls += ' today';

        var attrs = `
            data-date="${esc(day.date)}"
            data-status="${esc(day.status)}"
            data-price="${esc(day.price)}"
            data-season="${esc(day.seasonName)}"
            data-guest="${esc(day.guestName)}"
            data-resid="${esc(day.reservationId)}"
            data-nights="${esc(day.nightCount)}"
            data-resstatus="${esc(day.reservationStatus)}"
            data-room="${esc(room.roomName)}"
            data-roomid="${esc(room.roomId)}"
            data-roomcode="${esc(room.roomCode)}"
            data-blockedsource="${esc(day.blockedSource)}"
            data-externalurl="${esc(day.externalUrl)}"
            data-blockedstart="${esc(day.blockedStartDate)}"
            data-blockedend="${esc(day.blockedEndDate)}"
            data-guestcount="${esc(day.guestCount)}"
            data-source="${esc(day.source)}"
            data-guestfull="${esc(day.fullGuestLabel)}"`;

        return { cls: cls, attrs: attrs, isPast: isPast, isToday: isToday };
    }

    // ===== TAKVİM RENDER =====
    function renderCalendar(data) {
        lastData = data;

        document.getElementById('monthTitle').textContent = data.kind === 'month' ? data.monthName : data.title;
        document.getElementById('occupancySummary').textContent = `Genel Doluluk: %${data.overallOccupancyRate}`;

        renderRoomFilter(data);

        var layout = data.kind === 'range' ? 'table' : 'cards';
        [['layoutTableBtn', 'table'], ['layoutCardsBtn', 'cards']].forEach(function (pair) {
            var button = document.getElementById(pair[0]);
            if (button) {
                button.classList.toggle('active', layout === pair[1]);
                button.setAttribute('aria-pressed', String(layout === pair[1]));
            }
        });

        // Aralık okları yalnız tablo düzeninde görünür; açıklama her iki düzende ortada kalır.
        var legendBar = document.getElementById('calLegendBar');
        if (legendBar) legendBar.classList.toggle('has-range', layout === 'table');

        var container = document.getElementById('calendarContainer');
        container.classList.toggle('cal-layout-table', layout === 'table');
        container.classList.toggle('cal-layout-cards', layout === 'cards');

        var visible = Object.assign({}, data, {
            rooms: data.rooms.filter(r => !hiddenRoomIds.has(r.roomId))
        });

        if (visible.rooms.length === 0) {
            document.getElementById('calendarContainer').innerHTML =
                '<div class="alert alert-light border text-center mb-0">Filtrede seçili oda yok.</div>';
            return;
        }

        if (layout === 'table') renderCalendarTable(visible);
        else renderCalendarCards(visible);
    }

    // Satır = oda, sütun = gün. Oda adı sütunu ve gün başlığı sabitlenir (sticky).
    function renderCalendarTable(data) {
        var head = '<th class="cal-tbl-roomcol">Oda</th>';
        data.dates.forEach(function (date, i) {
            var dowIndex = date.getDay() === 0 ? 6 : date.getDay() - 1;
            var isWeekend = dowIndex >= 5;
            var isToday = date.getTime() === today.getTime();
            var monthStartCls = date.getDate() === 1 && i > 0 ? ' month-start' : '';
            // Aralık iki aya yayılabildiği için ilk sütunda ve her ayın 1'inde ay adı yazılır.
            var monthLabel = i === 0 || date.getDate() === 1
                ? `<span class="cal-tbl-mon">${date.toLocaleDateString('tr-TR', { month: 'short' })}</span>`
                : '';

            head += `<th class="cal-tbl-dayhead${isWeekend ? ' weekend' : ''}${isToday ? ' today' : ''}${monthStartCls}"${i === TBL_HALF ? ' data-center="1"' : ''}>
                        ${monthLabel}
                        <span class="d-block">${date.getDate()}</span>
                        <span class="cal-tbl-dow">${weekDays[dowIndex]}</span>
                     </th>`;
        });

        // 05.11.2026: gün kutuları yerine rezervasyon şeritleri (ivapms.com örnek takvimi). Hücreler ve data-* alanları
        // aynen kalır (gün detayı, hızlı rezervasyon); şerit, ilk gecesinin hücresine konur ve sonraki gecelerin
        // üzerine uzanır. Şerit hesaplaması admin-calendar-bars.js'tedir.
        var bars = window.AdminCalendarBars;
        var sourceNames = cfg.sourceNames || {};
        var body = '';
        for (const room of data.rooms) {
            body += `<tr>
                <th class="cal-tbl-roomcol" scope="row">
                    <span class="cal-tbl-roomname">${esc(room.roomName)}</span>
                    <span class="cal-tbl-roomcode">${esc(room.roomCode)} · %${Number(room.occupancyRate)}</span>
                </th>`;

            var segments = bars.buildSegments(room.days, data.dates,
                { prevDay: room.prevDay, nextDay: room.nextDay, today: today });
            var segmentAt = {};
            segments.forEach(function (s) { segmentAt[s.start] = s; });

            room.days.forEach(function (day, i) {
                var date = data.dates[i];
                var monthStartCls = date.getDate() === 1 && i > 0 ? ' month-start' : '';
                var weekendCls = date.getDay() === 0 || date.getDay() === 6 ? ' weekend' : '';
                if (!day) {
                    body += `<td class="cal-tbl-day nodata${weekendCls}${monthStartCls}"></td>`;
                    return;
                }
                var cell = dayCellData(room, day);
                var segment = segmentAt[i];
                var bar = segment ? renderBar(segment, room.roomName, sourceNames) : '';
                var title = day.status === 'available' || day.status === 'checkout'
                    ? `${room.roomName} · ${day.day} — Müsait`
                    : `${room.roomName} · ${day.day} — ${day.guestName || ''}`;

                body += `<td class="cal-tbl-day ${esc(cell.cls)}${weekendCls}${monthStartCls}${segment ? ' has-bar' : ''}" ${cell.attrs}
                             title="${esc(title)}"
                             onclick="showDayDetail(this)">${bar}</td>`;
            });
            body += '</tr>';
        }

        var container = document.getElementById('calendarContainer');
        container.innerHTML = `
            <div class="cal-table-wrap">
                <table class="cal-table">
                    <thead><tr>${head}</tr></thead>
                    <tbody>${body}</tbody>
                </table>
            </div>`;

        var wrap = container.querySelector('.cal-table-wrap');
        layoutBars(wrap);

        // Tablo ekrana sığmıyorsa merkez gün (açılışta bugün) görünür alanın ortasına kaydırılır.
        var centerTh = wrap.querySelector('th[data-center]');
        var roomTh = wrap.querySelector('thead .cal-tbl-roomcol');
        // (offsetLeft kullanılmaz: sticky başlıkta offsetParent tablo değil, sayfa gövdesi oluyor.)
        if (centerTh && roomTh && wrap.scrollWidth > wrap.clientWidth) {
            var wrapRect = wrap.getBoundingClientRect();
            var thRect = centerTh.getBoundingClientRect();
            var visibleMid = wrapRect.left + roomTh.offsetWidth + (wrap.clientWidth - roomTh.offsetWidth) / 2;
            wrap.scrollLeft += (thRect.left + thRect.width / 2) - visibleMid;
        }
    }

    // Şerit HTML'i: yazı ve ipucu/erişilebilir ad sunucu değerleri içerir, esc() ile kaçırılır. Klavyeyle odaklanır,
    // Enter/Boşluk ile açılır (calendarBarKey). Genişlik çizimden sonra hücrelere göre ölçülür (layoutBars);
    // --span ile verilen genişlik yalnız ölçüm öncesi ilk çizim içindir.
    function renderBar(segment, roomName, sourceNames) {
        var bars = window.AdminCalendarBars;
        var cls = 'cal-bar tone-' + segment.tone +
            (segment.allPast ? ' is-past' : '') +
            (segment.continuesLeft ? ' cont-left' : '') +
            (segment.continuesRight ? ' cont-right' : '');
        var pastPct = segment.allPast || !segment.pastNights ? 0 : Math.round(segment.pastNights / segment.span * 1000) / 10;
        var label = bars.barDescription(segment, roomName, sourceNames);
        return `<div class="${esc(cls)}" role="button" tabindex="0"
                     style="--span:${Number(segment.span)};--past:${Number(pastPct)}%"
                     data-start="${Number(segment.start)}" data-end="${Number(segment.end)}"
                     data-today="${Number(segment.todayIndex)}"
                     title="${esc(label)}" aria-label="${esc(label)}"
                     onclick="calendarBarClick(event, this)" onkeydown="calendarBarKey(event, this)">` +
            (segment.continuesLeft ? '<span class="cal-bar-cont" aria-hidden="true">‹</span>' : '') +
            `<span class="cal-bar-text" aria-hidden="true">${esc(bars.barText(segment))}</span>` +
            (segment.continuesRight ? '<span class="cal-bar-cont" aria-hidden="true">›</span>' : '') +
            '</div>';
    }

    // Şerit genişliği: ilk ve son gecenin hücre kenarları arası (sütun genişliği başlığa göre değişebildiği için ölçülür).
    var BAR_INSET = 2;
    function layoutBars(wrap) {
        if (!wrap) return;
        wrap.querySelectorAll('.cal-bar').forEach(function (bar) {
            var cells = bar.closest('tr').cells;
            var first = cells[1 + Number(bar.dataset.start)];
            var last = cells[1 + Number(bar.dataset.end)];
            if (!first || !last) return;
            var left = bar.classList.contains('cont-left') ? 0 : BAR_INSET;
            var right = bar.classList.contains('cont-right') ? 0 : BAR_INSET;
            // Konum hücrenin iç kenarından (ay başı sütununun kalın sol çizgisi hariç) ölçülür.
            var width = last.getBoundingClientRect().right - (first.getBoundingClientRect().left + first.clientLeft) - left - right;
            bar.style.left = left + 'px';
            bar.style.width = Math.max(width, 8) + 'px';
        });
    }

    var barResizeTimer = null;
    window.addEventListener('resize', function () {
        clearTimeout(barResizeTimer);
        barResizeTimer = setTimeout(function () {
            layoutBars(document.querySelector('#calendarContainer .cal-table-wrap'));
        }, 120);
    });

    // Şerite tıklama: tıklanan gecenin hücresi açılır (gün detayı, şu anki davranış). Hücrenin kendi onclick'i
    // ikinci kez çalışmasın diye olay durdurulur.
    function barCell(bar, index) {
        return bar.closest('tr').cells[1 + index];
    }

    function calendarBarClick(event, bar) {
        event.stopPropagation();
        var start = Number(bar.dataset.start);
        var end = Number(bar.dataset.end);
        var target = barCell(bar, start);
        for (var i = start; i <= end; i++) {
            var cell = barCell(bar, i);
            var rect = cell.getBoundingClientRect();
            if (event.clientX >= rect.left && event.clientX < rect.right) { target = cell; break; }
        }
        showDayDetail(target);
    }

    // Klavye: bugün şeridin içindeyse bugünün, değilse ilk görünen gecenin detayı açılır.
    function calendarBarKey(event, bar) {
        if (event.key !== 'Enter' && event.key !== ' ' && event.key !== 'Spacebar') return;
        event.preventDefault();
        event.stopPropagation();
        var todayIndex = Number(bar.dataset.today);
        showDayDetail(barCell(bar, todayIndex >= 0 ? todayIndex : Number(bar.dataset.start)));
    }

    function renderCalendarCards(data) {

        const firstDayOfMonth = new Date(data.year, data.month - 1, 1);
        let startDow = firstDayOfMonth.getDay() - 1;
        if (startDow < 0) startDow = 6;

        let html = '';

        for (const room of data.rooms) {
            html += `
            <div class="cal-room-card">
                <div class="cal-room-header">
                    <div>
                        <span class="cal-room-name">${esc(room.roomName)}</span>
                        <span class="text-muted ms-2" style="font-size:0.78rem;">(${esc(room.roomCode)})</span>
                    </div>
                    <div class="cal-room-stats">
                        <span class="occ-rate" style="color:${room.occupancyRate > 70 ? '#22c55e' : room.occupancyRate > 40 ? '#f59e0b' : '#ef4444'}">
                            %${Number(room.occupancyRate)}
                        </span>
                        doluluk · ${Number(room.occupiedDays)}/${Number(room.totalDays)} gün
                    </div>
                </div>
                <div class="cal-grid">`;

            for (const wd of weekDays) {
                html += `<div class="cal-weekday">${wd}</div>`;
            }

            for (let i = 0; i < startDow; i++) {
                html += '<div class="cal-day empty"></div>';
            }

            for (const day of room.days) {
                // Hücre sınıfı ve data-* alanları iki düzende de ortak (bkz. dayCellData).
                const cell = dayCellData(room, day);
                const isPast = cell.isPast;
                const cls = cell.cls;
                const dataAttrs = cell.attrs;

                const priceText = `₺${Math.round(day.price).toLocaleString('tr-TR')}`;
                const guestText = day.guestName || '';
                const seasonalDot = day.isSeasonal && !isPast ? '<span class="seasonal-dot"></span>' : '';

                let checkinBadge = '';
                let checkoutBadge = '';

                if (day.status === 'checkin') {
                    checkinBadge = '<span class="cal-checkin-badge">G</span>';
                } else if (day.status === 'checkout') {
                    checkoutBadge = '<span class="cal-checkout-badge">Ç</span>';
                } else if (day.status === 'checkin-checkout') {
                    checkoutBadge = '<span class="cal-checkout-badge">Ç</span>';
                    checkinBadge = '<span class="cal-checkin-badge">G</span>';
                }

                html += `
                    <div class="cal-day ${esc(cls)}" ${dataAttrs} onclick="showDayDetail(this)">
                        ${seasonalDot}
                        ${checkoutBadge}${checkinBadge}
                        <span class="day-num">${esc(day.day)}</span>
                        <span class="day-price">${esc(priceText)}</span>
                        ${guestText && !isPast && day.status !== 'checkout'
                        ? `<span class="day-guest">${esc(guestText)}</span>`
                        : ''}
                    </div>`;
            }

            html += `</div></div>`;
        }

        document.getElementById('calendarContainer').innerHTML = html;
    }

    // ===== AY DEĞİŞTİR =====
    // Tablo düzeninde aralık bir ay kayar (gün korunur, kısa ayda son güne çekilir).
    function changeMonth(delta) {
        if (currentLayout() === 'table') {
            var target = new Date(tblCenter.getFullYear(), tblCenter.getMonth() + delta, 1);
            var lastDay = new Date(target.getFullYear(), target.getMonth() + 1, 0).getDate();
            target.setDate(Math.min(tblCenter.getDate(), lastDay));
            tblCenter = target;
            syncMonthFromCenter();
        } else {
            calMonth += delta;
            if (calMonth > 12) { calMonth = 1; calYear++; }
            if (calMonth < 1) { calMonth = 12; calYear--; }
        }
        updateUrl();
        loadView();
    }

    // ===== GÜN BİLGİ PENCERESİ (26.11.2026) =====
    // Bugün sayfasının rezervasyon önizlemesiyle aynı pencere (.dash-sheet; telefonda alttan açılır). Rezervasyonlu gün
    // (dolu, giriş, giriş-çıkış, rezervasyonu girilmiş Booking/Airbnb kapatması): içerik sunucudan gelir
    // (/Admin/Calendar/ReservationSheet → Bugün önizlemesinin kısmi görünümleri; tutar dashboard.finance izniyle).
    // Rezervasyonsuz gün: admin-calendar-sheet.js. Düğmeler data-sheet-action taşır; işlem pencerenin açıldığı hücreden
    // okunur (sheetCell). Ön büro ve geçmiş gün kuralları değişmedi.
    const sheetModalEl = document.getElementById('dayDetailModal');
    const sheetBody = document.getElementById('dayDetailBody');
    const sheetCalc = window.AdminCalendarSheet;
    let sheetCell = null;
    let sheetSeq = 0;

    function sheetModal() { return bootstrap.Modal.getOrCreateInstance(sheetModalEl); }

    // Hücrenin değerleri (dataset değerleri yeniden çözülmüş metindir; pencerede esc/safeUrl ile yazılır).
    function dayData(el) {
        const status = el.dataset.status;
        const own = status !== 'checkout';
        return {
            status: own ? status : 'available',
            date: String(el.dataset.date || '').substring(0, 10),
            roomName: el.dataset.room,
            roomCode: el.dataset.roomcode,
            roomId: el.dataset.roomid,
            price: parseFloat(el.dataset.price),
            season: el.dataset.season,
            blockedSource: el.dataset.blockedsource,
            blockedStart: String(el.dataset.blockedstart || '').substring(0, 10),
            blockedEnd: String(el.dataset.blockedend || '').substring(0, 10),
            externalUrl: el.dataset.externalurl,
            guest: own ? (el.dataset.guestfull || el.dataset.guest) : '',
            nights: own ? el.dataset.nights : '',
            reservationId: own ? el.dataset.resid : '',
            isPast: el.classList.contains('past')
        };
    }

    function showDayDetail(el) {
        if (el.classList.contains('empty')) return;
        if (el.classList.contains('past') && (
            el.classList.contains('available') ||
            (!el.classList.contains('blocked') &&
                !el.classList.contains('occupied') &&
                !el.classList.contains('checkin') &&
                !el.classList.contains('checkin-checkout'))
        )) return;

        const d = dayData(el);
        const seq = ++sheetSeq;
        sheetCell = el;
        if (d.reservationId) {
            sheetBody.innerHTML = sheetCalc.loading();
            sheetModal().show();
            loadReservationSheet(d, seq);
        } else {
            sheetBody.innerHTML = sheetCalc.renderDay(d, {
                staffOnly: staffOnly,
                bookingHotelId: cfg.bookingExtranetHotelId,
                money: window.MoneyFormat.display
            });
            sheetModal().show();
        }
    }

    // Kullanıcıya gösterilecek hata (fetch'in kendi İngilizce mesajı gösterilmez).
    function sheetError(message) {
        const error = new Error(message);
        error.sheetMessage = true;
        return error;
    }

    function loadReservationSheet(d, seq) {
        fetch('/Admin/Calendar/ReservationSheet?id=' + encodeURIComponent(Number(d.reservationId)),
            { headers: { 'X-Requested-With': 'XMLHttpRequest' }, cache: 'no-store' })
            .then(function (resp) {
                if (resp.redirected) throw sheetError('Bu rezervasyonun bilgilerini görme yetkiniz yok.');
                if (resp.status === 404) throw sheetError('Rezervasyon bulunamadı; silinmiş olabilir.');
                if (!resp.ok) throw sheetError('Rezervasyon bilgisi yüklenemedi.');
                return resp.text();
            })
            .then(function (html) {
                if (seq !== sheetSeq) return;               // bu arada başka gün açıldı ya da pencere kapandı
                sheetBody.innerHTML = html;
                addExternalLink(d);
            })
            .catch(function (err) {
                if (seq !== sheetSeq) return;
                sheetBody.innerHTML = sheetCalc.failed(err && err.sheetMessage
                    ? err.message
                    : 'Rezervasyon bilgisi yüklenemedi. Bağlantınızı kontrol edip tekrar deneyin.', d.reservationId);
            });
    }

    // Kanal bağlantısı (Airbnb) hücreden gelir; yalnız http(s) ve DOM ile eklenir (metin kodlamasına gerek yok).
    function addExternalLink(d) {
        const actions = sheetBody.querySelector('[data-sheet-actions]');
        if (!actions || !sheetCalc.isSafeUrl(d.externalUrl)) return;
        const link = document.createElement('a');
        link.className = 'btn rp-btn rp-btn-secondary';
        link.href = String(d.externalUrl);
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        const icon = document.createElement('i');
        icon.className = 'bi bi-box-arrow-up-right';
        icon.setAttribute('aria-hidden', 'true');
        link.append(icon, " Airbnb'de Göster");
        actions.appendChild(link);
    }

    // Kapat/aç istek sürerken düğme kapalı kalır (çift dokunuşta ikinci istek gitmez).
    function whileBusy(button, promise) {
        button.disabled = true;
        Promise.resolve(promise).finally(function () {
            if (button.isConnected) button.disabled = false;
        });
    }

    sheetBody.addEventListener('click', function (event) {
        const button = event.target.closest('[data-sheet-action]');
        if (!button || button.disabled || !sheetCell || staffOnly) return;
        const d = dayData(sheetCell);
        const roomId = Number(d.roomId);
        switch (button.dataset.sheetAction) {
            case 'quick-reservation':
                openQuickReservation(roomId, d.roomName, d.date);
                break;
            case 'booking-reservation':
                // Bloğun gerçek başlangıç/bitiş tarihi: tıklanan gün bloğun ortasında olsa da bütün aralık dolar.
                openQuickReservation(roomId, d.roomName, d.blockedStart || d.date, {
                    checkOut: d.blockedEnd || null,
                    source: 'Booking',
                    paymentMethod: 'BookingPayment',
                    lockSourceAndPayment: true,
                    notes: 'Booking.com tarafından kapatılan tarih aralığı için eklendi.'
                });
                break;
            case 'block':
                whileBusy(button, blockDate(roomId, d.date));
                break;
            case 'unblock':
                whileBusy(button, unblockDate(roomId, d.date));
                break;
            case 'quick-edit':
                openQuickEdit(Number(button.dataset.reservationId), button.dataset.guest || '', d.date, d.date);
                break;
        }
    });

    sheetModalEl.addEventListener('hidden.bs.modal', function () {
        sheetSeq++;                                         // kapandıktan sonra gelen yanıt yazılmasın
        sheetCell = null;
        sheetBody.innerHTML = '';
    });

    const antiForgeryToken = document.querySelector('input[name="__RequestVerificationToken"]')?.value;

    // ===== GÜN KAPAT / AÇ =====
    // Sonuç yalnız kısa bildirimdir (13.11.2026, wwwroot/js/toast.js): başarıda pencere kapanır, takvim tazelenir,
    // "Suit 402 · 18 Kasım satışa kapatıldı." bildirimi çıkar ve değişen hücre kısa süre vurgulanır; hata, kullanıcı kapatana
    // kadar duran hata bildirimidir (gün penceresi açık kalır, yeniden denenebilir).
    function dayLabel(date) {
        const d = new Date(date + 'T00:00:00');
        return isNaN(d) ? date : d.toLocaleDateString('tr-TR', { day: 'numeric', month: 'long' });
    }

    function showDayError(text) {
        Toast.error(text);
    }

    function showDayDone(roomId, date, text) {
        Toast.success(text);
        const cell = document.querySelector('[data-roomid="' + CSS.escape(String(roomId)) + '"][data-date^="' + CSS.escape(date) + '"]');
        if (!cell) return;
        cell.classList.add('flash-highlight');
        setTimeout(() => cell.classList.remove('flash-highlight'), 4000);
    }

    async function changeDay(url, roomId, date, okText) {
        let data;
        try {
            const resp = await fetch(url, {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/x-www-form-urlencoded',
                    'RequestVerificationToken': antiForgeryToken
                },
                body: `roomId=${roomId}&date=${date}`
            });
            data = await resp.json();
        } catch {
            showDayError('İşlem tamamlanamadı. Bağlantınızı kontrol edip tekrar deneyin.');
            return;
        }
        if (!data.success) { showDayError(data.message || 'İşlem tamamlanamadı.'); return; }
        bootstrap.Modal.getInstance(document.getElementById('dayDetailModal'))?.hide();
        await loadCalendar();
        showDayDone(roomId, date, okText);
    }

    // Bildirimdeki oda adı, gün penceresinin başlığıyla aynı kaynaktan (hücrenin data-room değeri) alınır.
    // Toast metni textContent ile yazıldığı için ayrıca kaçırma gerekmez.
    function dayDoneText(roomId, date, suffix) {
        const cell = document.querySelector('[data-roomid="' + CSS.escape(String(roomId)) + '"][data-date^="' + CSS.escape(date) + '"]');
        const room = cell?.dataset.room;
        return (room ? room + ' · ' : '') + dayLabel(date) + suffix;
    }

    function blockDate(roomId, date) {
        return changeDay('/Admin/Calendar/BlockDate', roomId, date, dayDoneText(roomId, date, ' satışa kapatıldı.'));
    }

    function unblockDate(roomId, date) {
        return changeDay('/Admin/Calendar/UnblockDate', roomId, date, dayDoneText(roomId, date, ' satışa açıldı.'));
    }

    // ===== HIZLI REZERVASYON =====
    let qrRoomId = null;

    function openQuickReservation(roomId, roomName, dateStr, options) {
        options = options || {};
        qrRoomId = roomId;
        document.getElementById('quickResTitle').textContent = roomName + ' — Hızlı Rezervasyon';
        document.getElementById('qr_checkIn').value = dateStr;
        document.getElementById('qr_guestName').value = '';
        document.getElementById('qr_guestPhone').value = '';
        document.getElementById('qr_guestCount').value = '2';
        document.getElementById('qr_childCount').value = '0';
        renderCalendarChildAges('qr');
        document.getElementById('qr_totalPrice').value = '0';
        document.getElementById('qr_paidAmount').value = '0';
        document.getElementById('qr_notes').value = options.notes || 'Takvimden hızlı giriş';
        document.getElementById('qr_error').style.display = 'none';

        const sourceEl = document.getElementById('qr_source');
        const paymentEl = document.getElementById('qr_paymentMethod');

        // Modal her açılışta önceki kilitler temizlenir, sonra gerekiyorsa yeniden kilitlenir
        if (sourceEl) sourceEl.disabled = false;
        if (paymentEl) paymentEl.disabled = false;

        // Tanım Listeleri kodları (Heritage); Booking kapatmasından gelen kod pasif/silinmişse seçenek olarak eklenir.
        if (options.source) ensureOption('qr_source', String(options.source));
        if (options.paymentMethod) ensureOption('qr_paymentMethod', String(options.paymentMethod));
        if (sourceEl) sourceEl.value = options.source !== undefined && options.source !== null
            ? String(options.source) : 'Direct';
        if (paymentEl) paymentEl.value = options.paymentMethod !== undefined && options.paymentMethod !== null
            ? String(options.paymentMethod) : 'Cash';

        if (options.lockSourceAndPayment) {
            if (sourceEl) sourceEl.disabled = true;
            if (paymentEl) paymentEl.disabled = true;
        }

        const minCheckOut = new Date(dateStr);
        minCheckOut.setDate(minCheckOut.getDate() + 1);
        const minCheckOutStr = minCheckOut.toISOString().split('T')[0];

        const checkOutStr = options.checkOut || minCheckOutStr;
        document.getElementById('qr_checkOut').value = checkOutStr;
        document.getElementById('qr_checkOut').min = minCheckOutStr;

        const existing = bootstrap.Modal.getInstance(document.getElementById('dayDetailModal'));
        if (existing) existing.hide();
        setTimeout(function () {
            new bootstrap.Modal(document.getElementById('quickReservationModal')).show();
        }, 300);
    }

    async function submitQuickReservation(confirmStayRules) {
        const guestName = document.getElementById('qr_guestName').value.trim();
        const guestPhone = document.getElementById('qr_guestPhone').value.trim();
        const guestCount = document.getElementById('qr_guestCount').value;
        const childCount = document.getElementById('qr_childCount').value;
        const checkIn = document.getElementById('qr_checkIn').value;
        const checkOut = document.getElementById('qr_checkOut').value;
        const source = document.getElementById('qr_source').value;
        const payMethod = document.getElementById('qr_paymentMethod').value;
        const totalPrice = document.getElementById('qr_totalPrice').value;
        const paidAmount = document.getElementById('qr_paidAmount').value;
        const notes = document.getElementById('qr_notes').value;
        const errBox = document.getElementById('qr_error');

        if (!guestName) {
            errBox.textContent = 'Misafir adı zorunludur.';
            errBox.style.display = 'block';
            return;
        }
        if (!guestCount || parseInt(guestCount, 10) < 1) {
            errBox.textContent = 'Geçerli bir kişi sayısı giriniz.';
            errBox.style.display = 'block';
            return;
        }
        if (!checkOut || checkOut <= checkIn) {
            errBox.textContent = 'Geçerli bir çıkış tarihi seçiniz.';
            errBox.style.display = 'block';
            return;
        }
        const childAges = calendarChildAges('qr', errBox);
        if (childAges === null) return;
        errBox.style.display = 'none';

        const form = new URLSearchParams({
            roomId: qrRoomId, checkIn, checkOut, guestName, guestPhone, guestCount, childCount,
            source, paymentMethod: payMethod, totalPrice, paidAmount, notes
        });
        childAges.forEach(age => form.append('childAges', age));
        if (confirmStayRules === true) form.append('confirmStayRules', 'true');
        const resp = await fetch('/Admin/Calendar/QuickReservation', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded',
                'RequestVerificationToken': antiForgeryToken
            },
            body: form.toString()
        });

        const data = await resp.json();
        if (data.success) {
            bootstrap.Modal.getInstance(document.getElementById('quickReservationModal')).hide();
            loadCalendar();
            // ör. rezervasyon oluştu ama ön ödeme deftere yazılamadı: sunucu notu uyarı olarak gösterilir.
            PanelDialog.notice(data.message || 'Rezervasyon oluşturuldu.');
        } else if (data.code === 'StayRule' && confirmStayRules !== true) {
            // Kalış kuralı (en az gece / giriş-çıkış kapalı gün) panelde uyarıdır: yetkili onaylarsa yeniden gönderilir.
            if (await PanelDialog.confirm(data.message + '\n\nKurala rağmen kaydedilsin mi?', { title: 'Kalış kuralı', okText: 'Yine de kaydet' })) await submitQuickReservation(true);
        } else {
            // Sunucunun reddi işlem sonucudur: hata bildirimi (pencere açık kalır, düzeltilip yeniden gönderilebilir).
            Toast.error(data.message || 'Rezervasyon kaydedilemedi.');
        }
    }

    // ===== HIZLI DÜZENLE / SİL =====
    let qeResId = null;
    // Row version the modal was loaded with (string: ticks exceed JS safe integers). QuickEdit refuses to save over a
    // reservation that changed meanwhile (e.g. moved to another room) instead of writing the modal's stale values back.
    let qeVersion = '';
    // Alınan tutar formdan değişmez (tahsilat defteri); sunucuya yüklenen değer geri gönderilir, sunucu yok sayar.
    let qePaid = '0';

    // Heritage: alınan tutar bilgisi + kalan varsa "Tahsilat al" (SaaS: rezervasyon detayındaki Tahsilatlar bölümü, yeni sekme).
    function setQuickEditPaid(d) {
        const info = document.getElementById('qe_paidInfo');
        const link = document.getElementById('qe_collectBtn');
        if (!info) return;
        if (!d) { info.textContent = '—'; if (link) link.hidden = true; return; }
        const paid = Number(d.paidAmount || 0);
        const remaining = Math.max(0, Number(d.totalPrice || 0) - paid);
        const fmt = function (v) { return '₺' + v.toLocaleString('tr-TR', { maximumFractionDigits: 2 }); };
        info.textContent = fmt(paid) + (remaining > 0 ? ' · kalan ' + fmt(remaining) : ' · tamamı alındı');
        if (link) {
            link.href = '/Admin/ReservationManagement/Detail/' + Number(qeResId) + '#paymentLedger';
            link.hidden = !(remaining > 0) || String(d.status) === '4';
        }
    }
    // Kayıttaki değer listede yoksa (pasife alınmış ya da silinmiş tanım) seçenek olarak eklenir; aksi halde
    // select boş kalır ve kaydetmede başka bir değer gönderilirdi (Heritage).
    function ensureOption(selectId, value) {
        var sel = document.getElementById(selectId);
        if (!sel || !value || Array.prototype.some.call(sel.options, function (o) { return o.value === value; })) return;
        var opt = document.createElement('option');
        opt.value = value;
        var cfg = window.AdminCalendarConfig || {};
        var names = (selectId.indexOf('payment') >= 0 ? cfg.paymentNames : cfg.sourceNames) || {};
        opt.textContent = (names[value] || value) + ' (pasif)';
        sel.appendChild(opt);
    }

    const EXTERNAL_SOURCES = ['Booking', 'Airbnb'];   // dış kanal kodları (tarih/iptal kilitli)

    function setQuickEditLockState(isExternal) {
        const lockIds = ['qe_checkIn', 'qe_checkOut', 'qe_source', 'qe_status', 'qe_paymentMethod'];
        lockIds.forEach(id => {
            const el = document.getElementById(id);
            if (el.tagName === 'SELECT') {
                el.disabled = isExternal;
            } else {
                el.readOnly = isExternal;
            }
            el.classList.toggle('bg-light', isExternal);
        });

        document.getElementById('qe_externalNotice').style.display = isExternal ? 'block' : 'none';
        const deleteButton = document.getElementById('qe_deleteBtn');
        if (deleteButton) deleteButton.style.display = isExternal ? 'none' : 'inline-block';
    }

    async function openQuickEdit(resId, guestName, checkIn, checkOut) {
        if (staffOnly) return;
        qeResId = resId;
        qeVersion = '';
        document.getElementById('quickEditTitle').textContent = '#' + resId + ' — Düzenle';
        document.getElementById('qe_reservationId').value = resId;
        document.getElementById('qe_guestName').value = guestName || '';
        document.getElementById('qe_checkIn').value = checkIn || '';
        document.getElementById('qe_checkOut').value = checkOut || '';
        document.getElementById('qe_guestCount').value = '1';
        document.getElementById('qe_childCount').value = '0';
        quickEditLegacyAges = false;
        quickEditOriginalChildren = 0;
        renderCalendarChildAges('qe');
        document.getElementById('qe_totalPrice').value = '0';
        qePaid = '0';
        setQuickEditPaid(null);
        document.getElementById('qe_status').value = '0';
        document.getElementById('qe_notes').value = '';
        document.getElementById('qe_error').style.display = 'none';
        setQuickEditLockState(false);

        try {
            const resp = await fetch('/Admin/ReservationManagement/GetForQuickEdit?id=' + resId);
            if (resp.ok) {
                const d = await resp.json();
                document.getElementById('qe_guestName').value = d.guestName || '';
                document.getElementById('qe_guestPhone').value = d.guestPhone || '';
                document.getElementById('qe_guestCount').value = d.guestCount || '1';
                document.getElementById('qe_childCount').value = d.childCount || '0';
                quickEditOriginalChildren = parseInt(d.childCount, 10) || 0;
                quickEditLegacyAges = quickEditOriginalChildren > 0 && (!d.childAges || d.childAges.length === 0);
                renderCalendarChildAges('qe', d.childAges || []);
                document.getElementById('qe_checkIn').value = d.checkIn || '';
                document.getElementById('qe_checkOut').value = d.checkOut || '';
                ensureOption('qe_source', d.source);
                ensureOption('qe_paymentMethod', d.paymentMethod);
                document.getElementById('qe_source').value = d.source || 'Direct';
                document.getElementById('qe_paymentMethod').value = d.paymentMethod || 'Cash';
                document.getElementById('qe_totalPrice').value = d.totalPrice || '0';
                qePaid = String(d.paidAmount || '0');
                setQuickEditPaid(d);
                document.getElementById('qe_status').value = d.status || '0';
                document.getElementById('qe_notes').value = d.notes || '';
                qeVersion = d.version || '';

                const isExternal = EXTERNAL_SOURCES.includes(String(d.source));
                setQuickEditLockState(isExternal);
            }
        } catch (e) { /* devam et */ }

        const existing = bootstrap.Modal.getInstance(document.getElementById('dayDetailModal'));
        if (existing) existing.hide();
        setTimeout(function () {
            new bootstrap.Modal(document.getElementById('quickEditModal')).show();
        }, 300);
    }

    async function submitQuickEdit(confirmStayRules) {
        const guestName = document.getElementById('qe_guestName').value.trim();
        const guestPhone = document.getElementById('qe_guestPhone').value.trim();
        const guestCount = document.getElementById('qe_guestCount').value;
        const childCount = document.getElementById('qe_childCount').value;
        const checkIn = document.getElementById('qe_checkIn').value;
        const checkOut = document.getElementById('qe_checkOut').value;
        const source = document.getElementById('qe_source').value;
        const payMethod = document.getElementById('qe_paymentMethod').value;
        const totalPrice = document.getElementById('qe_totalPrice').value;
        const paidAmount = qePaid;
        const status = document.getElementById('qe_status').value;
        const notes = document.getElementById('qe_notes').value;
        const errBox = document.getElementById('qe_error');

        if (!guestName) {
            errBox.textContent = 'Misafir adı zorunludur.';
            errBox.style.display = 'block';
            return;
        }
        if (!guestCount || parseInt(guestCount, 10) < 1) {
            errBox.textContent = 'Geçerli bir kişi sayısı giriniz.';
            errBox.style.display = 'block';
            return;
        }
        const childAges = calendarChildAges('qe', errBox);
        if (childAges === null) return;
        errBox.style.display = 'none';

        const form = new URLSearchParams({
            reservationId: qeResId, checkIn, checkOut, guestName, guestPhone, guestCount, childCount,
            source, paymentMethod: payMethod, totalPrice, paidAmount, status, notes, version: qeVersion
        });
        childAges.forEach(age => form.append('childAges', age));
        if (confirmStayRules === true) form.append('confirmStayRules', 'true');
        const resp = await fetch('/Admin/Calendar/QuickEdit', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded',
                'RequestVerificationToken': antiForgeryToken
            },
            body: form.toString()
        });

        const data = await resp.json();
        if (data.success) {
            bootstrap.Modal.getInstance(document.getElementById('quickEditModal')).hide();
            PanelDialog.notice('Rezervasyon kaydedildi.' + (data.kbsNote || ''));   // otomatik KBS bildirimi sonucu eklenir
            loadCalendar();
        } else if (data.code === 'StayRule' && confirmStayRules !== true) {
            if (await PanelDialog.confirm(data.message + '\n\nKurala rağmen kaydedilsin mi?', { title: 'Kalış kuralı', okText: 'Yine de kaydet' })) await submitQuickEdit(true);
        } else {
            Toast.error(data.message || 'Rezervasyon kaydedilemedi.');
        }
    }

    async function submitQuickDelete() {
        if (!await PanelDialog.confirm('Bu rezervasyon kalıcı olarak silinecek. Bu işlem geri alınamaz.', { title: 'Rezervasyon silinsin mi?', okText: 'Kalıcı sil', danger: true })) return;

        const errBox = document.getElementById('qe_error');
        errBox.style.display = 'none';

        const resp = await fetch('/Admin/Calendar/QuickDelete', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/x-www-form-urlencoded',
                'RequestVerificationToken': antiForgeryToken
            },
            body: 'reservationId=' + qeResId
        });

        const data = await resp.json();
        if (data.success) {
            bootstrap.Modal.getInstance(document.getElementById('quickEditModal')).hide();
            Toast.success('Rezervasyon silindi.');
            loadCalendar();
        } else {
            Toast.error(data.message || 'Rezervasyon silinemedi.');
        }
    }

    // ===== EXPORT URL KOPYALA =====
    function copyExportUrl(roomCode) {
        const input = document.getElementById(`exportUrl_${roomCode}`);
        const icon = document.getElementById(`clipIcon_${roomCode}`);
        navigator.clipboard.writeText(input.value).then(() => {
            icon.className = 'bi bi-check text-success';
            setTimeout(() => icon.className = 'bi bi-clipboard', 2000);
        });
    }

    // ===== TOPLU SATIŞA AÇ / KAPAT (tarih aralığı, çoklu oda) =====
    function bulkResult(cls, msg) {
        var box = document.getElementById('bulk_result');
        box.className = 'alert py-2 px-3 small mt-3 mb-0 ' + cls;
        box.textContent = msg;
        box.style.display = 'block';
    }

    function openBulkBlock() {
        document.querySelectorAll('.bulk-room-cb').forEach(function (cb) { cb.checked = false; });
        var box = document.getElementById('bulk_result');
        if (box) box.style.display = 'none';
        var iso = formatDateParam(new Date());
        document.getElementById('bulk_start').value = iso;
        document.getElementById('bulk_end').value = iso;
        new bootstrap.Modal(document.getElementById('bulkBlockModal')).show();
    }

    function bulkToggleAllRooms() {
        var cbs = Array.prototype.slice.call(document.querySelectorAll('.bulk-room-cb'));
        var allChecked = cbs.length > 0 && cbs.every(function (c) { return c.checked; });
        cbs.forEach(function (c) { c.checked = !allChecked; });
    }

    async function submitBulkRange(action) {
        var roomIds = Array.prototype.slice.call(document.querySelectorAll('.bulk-room-cb:checked'))
            .map(function (c) { return c.value; });
        var start = document.getElementById('bulk_start').value;
        var end = document.getElementById('bulk_end').value;

        if (roomIds.length === 0) { bulkResult('alert-danger', 'En az bir oda seçin.'); return; }
        if (!start || !end) { bulkResult('alert-danger', 'Başlangıç ve bitiş tarihi seçin.'); return; }
        if (end < start) { bulkResult('alert-danger', 'Bitiş tarihi başlangıçtan önce olamaz.'); return; }

        var url = action === 'block' ? '/Admin/Calendar/BlockRange' : '/Admin/Calendar/UnblockRange';
        var blockBtn = document.getElementById('bulk_blockBtn');
        var unblockBtn = document.getElementById('bulk_unblockBtn');
        blockBtn.disabled = true; unblockBtn.disabled = true;

        var params = new URLSearchParams();
        roomIds.forEach(function (id) { params.append('roomIds', id); });
        params.append('startDate', start);
        params.append('endDate', end);

        try {
            var resp = await fetch(url, {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/x-www-form-urlencoded',
                    'RequestVerificationToken': antiForgeryToken
                },
                body: params.toString()
            });
            var data = await resp.json();
            blockBtn.disabled = false; unblockBtn.disabled = false;
            // İşlem sonucu kısa bildirimdir; yukarıdaki seçim uyarıları (oda/tarih) form doğrulaması olarak pencerede kalır.
            var box = document.getElementById('bulk_result');
            if (box) box.style.display = 'none';
            if (data.success) {
                Toast.success(data.message || (action === 'block' ? 'Seçili günler satışa kapatıldı.' : 'Seçili günler satışa açıldı.'));
                loadCalendar();
            } else {
                Toast.error(data.message || 'İşlem başarısız.');
            }
        } catch (e) {
            blockBtn.disabled = false; unblockBtn.disabled = false;
            Toast.error('Bağlantı hatası, tekrar deneyin.');
        }
    }

    loadCalendar();

    window.openBulkBlock = openBulkBlock;
    window.bulkToggleAllRooms = bulkToggleAllRooms;
    window.submitBulkRange = submitBulkRange;
    window.changeMonth = changeMonth;
    window.shiftTableRange = shiftTableRange;
    window.showDayDetail = showDayDetail;
    window.calendarBarClick = calendarBarClick;
    window.calendarBarKey = calendarBarKey;
    window.blockDate = blockDate;
    window.unblockDate = unblockDate;
    window.openQuickReservation = openQuickReservation;
    window.submitQuickReservation = submitQuickReservation;
    window.openQuickEdit = openQuickEdit;
    window.submitQuickEdit = submitQuickEdit;
    window.submitQuickDelete = submitQuickDelete;
    window.copyExportUrl = copyExportUrl;
    window.setCalendarLayout = setCalendarLayout;
    window.toggleRoomFilter = toggleRoomFilter;
    window.selectAllRooms = selectAllRooms;
})();

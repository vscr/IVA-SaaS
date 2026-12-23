// ===== PMS — Rezervasyon wizardı (28.09.2026) =====
// Klasik ekrana ALTERNATİF sunum. Kendi fiyat/kayıt hesabı YOKTUR:
//   • oda arama      GET  /Reservation/SearchRooms   (klasik CheckMultiRoom ile aynı çekirdek)
//   • oda doğrulama  GET  /Reservation/CheckAvailability (güncel müsaitlik + odanın ek hizmetleri)
//   • fiyat          POST /Reservation/Quote          (kayıtla aynı hesap; ExpectedTotal buradan)
//   • kayıt          POST /Reservation/Create         (oda kilidi, atomik grup, ClientRequestId)
// Her istek türü bir sürüm numarası alır; yeni istek eskisini iptal eder ve yalnız güncel yanıt
// işlenir. Kişisel bilgiler URL'ye, analitiğe ya da tarayıcı deposuna yazılmaz.
(function () {
    'use strict';

    var form = typeof document === 'undefined' ? null : document.getElementById('rwForm');
    var cfg = form ? JSON.parse(form.dataset.wizardConfig) : {};
    var S = cfg.s || {};
    var lang = cfg.lang || 'tr';
    var urls = cfg.urls || {};

    // ===== SAF METİN YARDIMCILARI (sayfasız denenebilir: IVA.HotelManagement.Tests/js) =====
    // Tutar burada HESAPLANMAZ; sunucunun döndüğü değerler yalnız metne çevrilir.
    var Text = {
        // Adımın ana düğmesi genel "Devam" yerine sonraki adımı söyler. Ek hizmet adımı seçili odalarda yoksa atlanır.
        nextLabel: function (step, extrasVisible, payment, S) {
            if (step === 0) return S.search;
            if (step === 1) return (extrasVisible ? S.nextExtras : S.nextGuest) || S.continue;
            if (step === 2) return S.nextGuest || S.continue;
            if (step === 3) return S.nextPayment || S.continue;
            return payment === 'CreditCard' ? S.submitCard : S.submitRequest;
        },
        // Hizmet kartı: "₺350 · yetişkin başı / gece · Bu konaklama için ₺1.400". stayAmount sunucudan (ExtraServicePrice.StayAmount,
        // kayıttaki hesap); bilinmiyorsa yalnız birim fiyat yazılır.
        extraPriceLine: function (unitPrice, pricingType, stayAmount, S, money) {
            var scope = pricingType === 1 ? S.perPersonNight : S.fixedPerRoom;
            var line = money(unitPrice) + ' · ' + scope;
            if (stayAmount !== undefined && stayAmount !== null && S.stayAmount)
                line += ' · ' + String(S.stayAmount).replace('{0}', money(stayAmount));
            return line;
        },
        // Mobil alt çubuk: tek odada oda adı, çok odada oda sayısı; seçim yoksa boş.
        mobileRoomLabel: function (rooms, S) {
            if (!rooms || !rooms.length) return '';
            return rooms.length === 1 ? rooms[0].name : String(S.roomsCount || '{0}').replace('{0}', rooms.length);
        },
        // Sonuç sayacı: "3 bungalov" / "1 bungalow". Tekil şablon yalnız sunucu verdiyse (İngilizce birim adı,
        // docs/GUEST_ROOM_CARDS.md §4); yoksa her sayıda aynı şablon.
        resultCount: function (count, S) {
            var template = count === 1 && S.resultCountOne ? S.resultCountOne : S.resultCount;
            return String(template || '').replace('{0}', count);
        }
    };
    window.ReservationWizardText = Text;

    // ===== HATA AYRIMI (H7, 29.11.2026; sayfasız denenebilir: IVA.HotelManagement.Tests/js) =====
    // "Bağlantı kesildi" yalnız ağ sınırında oluşan hatada gösterilir: fetch reddi, okunamayan/JSON olmayan gövde,
    // HTTP ya da sunucu yanıt hatası. Çizim/programlama hatası (ör. eksik betik) ağ hatası diye gizlenmez: konsola
    // yazılır (yalnız hata nesnesi; kişisel veri yok) ve misafire genel hata metni gösterilir. İptal (AbortError) aynen geçer.
    var Failure = {
        // Ağ sınırındaki hatayı işaretler; iptal ve zaten işaretli hata olduğu gibi döner.
        mark: function (err) {
            if (err && (err.name === 'AbortError' || err.rwNetwork)) return err;
            var marked = new Error('network');
            marked.name = 'NetworkError';
            marked.rwNetwork = true;
            marked.cause = err;
            return marked;
        },
        // fetch(...) ya da res.json() sözü: reddedilirse işaretli hata atar.
        net: function (promise) {
            return Promise.resolve(promise).then(null, function (err) { throw Failure.mark(err); });
        },
        // Sunucu yanıtı kullanılamaz (HTTP hatası, data.error): ağ/yanıt hatası sayılır.
        http: function (reason) {
            var err = new Error(reason || 'http');
            err.name = 'HttpError';
            err.rwNetwork = true;
            return err;
        },
        isNetwork: function (err) { return !!(err && (err.rwNetwork || err.tooMany)); },
        // Misafire gösterilecek metin: hız sınırı → tooMany, ağ/yanıt → network, diğerleri → genel metin (konsola yazılır).
        message: function (err, texts, where) {
            texts = texts || {};
            if (err && err.tooMany) return texts.tooMany || texts.network;
            if (Failure.isNetwork(err)) return texts.network;
            Failure.report(where, err);
            return texts.generic || texts.network;
        },
        report: function (where, err) {
            if (typeof console !== 'undefined' && console.error) console.error('[reservation-wizard] ' + (where || 'error'), err);
        }
    };
    window.ReservationWizardFailure = Failure;

    // ===== SAF SEÇİM / GALERİ KURALLARI (sayfasız denenebilir: IVA.HotelManagement.Tests/js) =====
    // Listedeki "Odayı seç" ile oda penceresindeki "Bu odayı seç" AYNI kuraldan geçer (addRoom → planAdd): oda sınırı,
    // kişi dağılımı (her odada en az bir yetişkin). Girdiler değiştirilmez; sonuç yeni bir oda listesidir.
    var Rooms = {
        // Yeni odaya kalan kişiler yazılır; kalan yetişkin yoksa en kalabalık odadan bir yetişkin alınır.
        assignGuests: function (entry, others, adults, children) {
            var sumOf = function (list, f) { return list.reduce(function (t, x) { return t + (Number(x[f]) || 0); }, 0); };
            var restAdults = adults - sumOf(others, 'guestCount');
            if (restAdults <= 0) {
                var donor = others.reduce(function (best, r) { return !best || r.guestCount > best.guestCount ? r : best; }, null);
                if (!donor || donor.guestCount <= 1) return false;
                donor.guestCount--;
                restAdults = 1;
            }
            entry.guestCount = Math.min(restAdults, entry.capacity);
            var restChildren = children - sumOf(others, 'childCount');
            entry.childCount = Math.max(0, Math.min(restChildren, entry.maxChildren));
            return true;
        },
        // Oda eklenirse seçim ne olur: { refusal: '' | 'tooManyRooms' | 'noMoreAdults', rooms, entry }.
        planAdd: function (card, rooms, opts) {
            var others = (rooms || []).map(function (r) { return Object.assign({}, r); });
            var entry = { id: card.id, name: card.bookingName || card.name, capacity: card.capacity, maxChildren: card.maxChildren,
                ratePlanId: opts.plan ? parseInt(opts.plan, 10) : null, guestCount: 0, childCount: 0 };
            if (opts.limit && others.length >= opts.limit) return { refusal: 'tooManyRooms', rooms: rooms || [], entry: null };
            if (!Rooms.assignGuests(entry, others, opts.adults, opts.children)) return { refusal: 'noMoreAdults', rooms: rooms || [], entry: null };
            return { refusal: '', rooms: others.concat([entry]), entry: entry };
        },
        groupCards: function (cards, groups) {
            var byId = new Map(cards.map(function (card) { return [card.id, card]; }));
            var byMember = new Map();
            (groups || []).forEach(function (group) {
                var members = group.ids.map(function (id) { return byId.get(id); }).filter(Boolean);
                if (members.length < 2) return;
                var entry = { name: group.name, members: members };
                members.forEach(function (card) { byMember.set(card.id, entry); });
            });
            var shown = new Set();
            return cards.flatMap(function (card) {
                var group = byMember.get(card.id);
                if (!group) return [{ name: card.name, members: [card] }];
                if (shown.has(group)) return [];
                shown.add(group);
                return [group];
            });
        },
        planQuantity: function (cards, rooms, quantity, opts) {
            var ids = new Set(cards.map(function (card) { return card.id; }));
            var assigned = rooms.filter(function (room) { return ids.has(room.id); });
            if (quantity <= assigned.length) {
                var removed = new Set(assigned.slice(quantity).map(function (room) { return room.id; }));
                return { refusal: '', rooms: rooms.filter(function (room) { return !removed.has(room.id); }) };
            }

            var next = rooms;
            var picked = new Set(assigned.map(function (room) { return room.id; }));
            var available = cards.filter(function (card) { return !picked.has(card.id); });
            if (quantity > cards.length) return { refusal: 'tooManyRooms', rooms: rooms };
            for (var i = 0; i < quantity - assigned.length; i++) {
                var attempt = Rooms.planAdd(available[i], next, opts);
                if (attempt.refusal) return { refusal: attempt.refusal, rooms: rooms };
                next = attempt.rooms;
            }
            return { refusal: '', rooms: next };
        },
        // Çocuk yaşları odalara seçim sırasıyla düşer (sunucudaki ChildPolicy.SplitAges ile aynı). Eksikse null.
        childAgesFor: function (rooms, index, ages) {
            var start = 0;
            for (var i = 0; i < index; i++) start += rooms[i].childCount || 0;
            var count = rooms[index] ? rooms[index].childCount || 0 : 0;
            if (!count) return [];
            var list = (ages || []).slice(start, start + count);
            return list.length === count ? list : null;
        },
        // Penceredeki seçim düğmesinin durumu: blocked (kalış kuralı) | refused (eklenemez) | selected | select.
        dialogAction: function (o) {
            if (o.ruleNote) return { mode: 'blocked', pressed: false, disabled: true, removable: false, note: o.ruleNote };
            if (o.selected) return { mode: 'selected', pressed: true, disabled: false, removable: true, note: '' };
            if (o.refusal) return { mode: 'refused', pressed: false, disabled: true, removable: false, note: o.refusal };
            return { mode: 'select', pressed: false, disabled: false, removable: false, note: '' };
        },
        // Galeri kuralları (sonda başa dönme, "1 / N", kaydırma, ok tuşları) burada değil: oda sayfasıyla ortak modül
        // wwwroot/js/room-gallery.js (window.RoomGallery). docs/GUEST_ROOM_CARDS.md §6.
        // /Room/StayQuote sorgusu: sihirbazın bu odaya yazacağı kişi/çocuk/yaş ve plan (toplam ve koşul sunucudan).
        stayQuoteQuery: function (p) {
            var q = '?roomId=' + p.roomId + '&checkIn=' + encodeURIComponent(p.checkIn) + '&checkOut=' + encodeURIComponent(p.checkOut) +
                '&guests=' + p.guests;
            if (p.children > 0 && p.childAges && p.childAges.length === p.children)
                q += '&children=' + p.children + '&childAges=' + encodeURIComponent(p.childAges.join(','));
            if (p.ratePlanId) q += '&ratePlanId=' + p.ratePlanId;
            if (p.policyGuests && p.policyGuests > p.guests) q += '&policyGuests=' + p.policyGuests;
            return q;
        },
        // Oda penceresinin planı (24.11.2026, H1): seçili odada odanın planı; seçili değilse kartta işaretli plan (tip kartındaki
        // "Fiyat seçeneği" listesi), o da yoksa plan filtresi, en sonda Standart (''). Tutar ve koşul bu planla StayQuote'a
        // sorulur, penceredeki "Bu odayı seç" de odayı bu planla ekler; pencere kartta görünen seçeneği kaybetmez.
        dialogPlan: function (o) {
            if (o.selected !== null && o.selected !== undefined) return String(o.selected);
            if (!o.hasPlans) return '';
            if (o.card !== null && o.card !== undefined) return String(o.card);
            return o.filter ? String(o.filter) : '';
        },
        // Koşul metninin ilk satırı (alt çubukta kısa özet; tam metin pencerenin gövdesinde).
        firstLine: function (text) {
            var lines = String(text || '').split('\n').map(function (l) { return l.trim(); }).filter(Boolean);
            return lines.length ? lines[0] : '';
        }
    };
    window.ReservationWizardRooms = Rooms;
    if (!form) return;

    var $ = function (id) { return document.getElementById(id); };

    var els = {
        checkIn: $('rwCheckIn'), checkOut: $('rwCheckOut'),
        guestCount: $('rwGuestCount'), childCount: $('rwChildCount'),
        adultsValue: $('rwAdultsValue'), childrenValue: $('rwChildrenValue'),
        datesHelp: $('rwDatesHelp'), datesError: $('rwDatesError'),
        searchBtn: $('rwSearchBtn'), searchStatus: $('rwSearchStatus'),
        roomId: $('rwRoomId'), additionalRooms: $('rwAdditionalRooms'), roomSelections: $('rwRoomSelections'),
        extraInputs: $('rwExtraInputs'), expectedTotal: $('rwExpectedTotal'),
        clientRequestId: $('rwClientRequestId'), termsVersion: $('rwTermsVersion'),
        ratePlanId: $('rwRatePlanId'),
        alert: $('rwAlert'), live: $('rwLive'),
        singleList: $('rwSingleList'), roomsEmpty: $('rwRoomsEmpty'),
        roomsContext: $('rwRoomsContext'), roomsNotice: $('rwRoomsNotice'),
        toolbar: $('rwToolbar'), resultCount: $('rwResultCount'), sort: $('rwSort'),
        filters: $('rwFilters'), filterChips: $('rwFilterChips'),
        planFilterWrap: $('rwPlanFilterWrap'), planFilter: $('rwPlanFilter'),
        budgetWrap: $('rwBudgetWrap'), budget: $('rwBudget'), budgetValue: $('rwBudgetValue'),
        extras: $('rwExtras'),
        summary: $('rwSummary'), summaryBody: $('rwSummaryBody'), summaryTotal: $('rwSummaryTotal'),
        policy: $('rwPolicy'), review: $('rwReview'),
        mobileBar: $('rwMobileBar'), mobileTotal: $('rwMobileTotal'), mobileAction: $('rwMobileAction'),
        mobileRoom: $('rwMobileRoom'), skipExtras: $('rwSkipExtras'),
        mobileToggle: $('rwMobileSummaryToggle'), summaryClose: $('rwSummaryClose'),
        summaryAction: $('rwSummaryAction'),
        submit: $('rwSubmit'), terms: $('AcceptTerms'),
        priceConfirm: $('rwPriceConfirm'), priceConfirmText: $('rwPriceConfirmText'), priceConfirmCheck: $('rwPriceConfirmCheck'),
        roomDialog: $('rwRoomDialog'), roomDialogTitle: $('rwRoomDialogTitle'), roomDialogBody: $('rwRoomDialogBody'),
        legalDialog: $('rwLegalDialog'), legalDialogTitle: $('rwLegalDialogTitle'), legalDialogBody: $('rwLegalDialogBody'),
        legalDialogLink: $('rwLegalDialogLink'), legalTemplates: $('rwLegalTemplates'),
        calToggle: $('rwCalendarToggle'), calendar: $('rwCalendar'), calGrid: $('rwCalGrid'),
        calRange: $('rwCalRange'), calPrev: $('rwCalPrev'), calNext: $('rwCalNext'),
        calHint: $('rwCalHint'), calPriceNote: $('rwCalPriceNote')
    };

    var panels = Array.prototype.slice.call(document.querySelectorAll('.rw-panel'));
    var stepButtons = Array.prototype.slice.call(document.querySelectorAll('.rw-step'));
    var STEP_COUNT = panels.length;

    // ===== DURUM =====
    var state = {
        step: 0,
        maxStep: 0,
        adults: parseInt(els.guestCount.value, 10) || 1,
        children: parseInt(els.childCount.value, 10) || 0,
        search: null,              // son başarılı SearchRooms yanıtı
        searchKey: null,           // yanıtın ait olduğu tarih/kişi anahtarı
        sort: 'recommended',
        layout: 'list',
        filters: {},
        planFilter: 'all',         // all | std | plan numarası
        budget: null,              // konaklama toplamı üst sınırı (null = sınırsız)
        selection: null,           // { rooms: [{ id, name, capacity, maxChildren, guestCount, childCount, ratePlanId }] }; ratePlanId null = Standart
        verified: false,           // seçilen odaların güncel müsaitliği doğrulandı mı
        roomExtras: {},            // roomId → CheckAvailability ek hizmet listesi
        roomPolicies: {},          // roomId → CheckAvailability koşulu
        selectedExtras: {},        // "oda:hizmet" → { roomId, id }
        extraAmounts: {},          // "oda:hizmet" → son fiyat dökümündeki bu konaklama tutarı (Quote extraOptions)
        policy: null,
        quote: null,
        quoteState: 'none',        // none | pending | ok | error
        quoteError: '',
        priceConfirmPending: false,
        submitting: false,
        preselectHandled: false,
        legalDocs: null
    };

    // ===== YARDIMCILAR =====
    function esc(v) {
        return String(v === undefined || v === null ? '' : v)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#039;');
    }

    function fmt(template) {
        var args = Array.prototype.slice.call(arguments, 1);
        return String(template || '').replace(/\{(\d+)\}/g, function (_, i) { return args[i] !== undefined ? args[i] : ''; });
    }

    // Kalış kuralına takılan odanın notu (en az gece, Faz 6.5; giriş/çıkış kapalı gün, 06.10.2026 Faz 6.8a); yoksa ''.
    // Not olan oda görünür ama seçilemez.
    function ruleNote(r) {
        if (!r) return '';
        if (r.arrivalClosed) return S.closedArrivalNote || '';
        if (r.departureClosed) return S.closedDepartureNote || '';
        if (r.minNights) return fmt(S.minStayNote, r.minNights);
        return r.maxNights ? fmt(S.maxStayNote, r.maxNights) : '';
    }

    // site.js'deki formatPrice ile aynı biçim (klasik ekranla tutarlı).
    function money(amount) {
        return (S.currency || '') + window.MoneyFormat.display(amount);
    }

    // catch bloklarının ortak metni (Failure.message): ağ/yanıt hatasında verilen metin, diğer hatada genel metin.
    function failText(err, networkText, where) {
        return Failure.message(err, { network: networkText, generic: S.submitError, tooMany: S.tooMany }, where);
    }

    var dateLocale = lang === 'ar' ? 'ar-u-ca-gregory' : (lang === 'en' ? 'en-GB' : 'tr-TR');
    function parseDate(s) {
        if (!s || !/^\d{4}-\d{2}-\d{2}$/.test(s)) return null;
        var p = s.split('-');
        var d = new Date(+p[0], +p[1] - 1, +p[2]);
        return isNaN(d.getTime()) ? null : d;
    }
    function iso(d) {
        return d.getFullYear() + '-' + String(d.getMonth() + 1).padStart(2, '0') + '-' + String(d.getDate()).padStart(2, '0');
    }
    function addDays(d, n) { var r = new Date(d.getTime()); r.setDate(r.getDate() + n); return r; }
    function dayDiff(a, b) { return Math.round((b - a) / 86400000); }
    function fmtDate(d, opts) {
        try { return new Intl.DateTimeFormat(dateLocale, opts || { day: 'numeric', month: 'short', year: 'numeric' }).format(d); }
        catch (_) { return iso(d); }
    }

    function plural(n, one, many) { return n + ' ' + (n === 1 ? one : many); }
    function guestText(adults, children) {
        var t = plural(adults, S.adult, S.adults);
        if (children > 0) t += ', ' + plural(children, S.child, S.children);
        return t;
    }

    function announce(msg) {
        if (!els.live) return;
        els.live.textContent = '';
        setTimeout(function () { els.live.textContent = msg || ''; }, 30);
    }

    function showAlert(message, opts) {
        opts = opts || {};
        els.alert.innerHTML = '';
        var p = document.createElement('p');
        p.textContent = message || S.submitError || '';
        els.alert.appendChild(p);
        if (opts.retry) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'btn rw-btn-ghost rw-alert-retry';
            b.textContent = opts.retryLabel || S.retry;
            b.addEventListener('click', function () { hideAlert(); opts.retry(); });
            els.alert.appendChild(b);
        }
        els.alert.hidden = false;
        if (opts.focus !== false) {
            els.alert.focus({ preventScroll: true });
            els.alert.scrollIntoView({ behavior: prefersReducedMotion() ? 'auto' : 'smooth', block: 'center' });
        }
    }
    function hideAlert() { els.alert.hidden = true; els.alert.innerHTML = ''; }

    function prefersReducedMotion() {
        return window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    }

    // ===== İSTEK SÜRÜMLERİ =====
    var seq = {};
    var aborters = {};
    function begin(kind) {
        seq[kind] = (seq[kind] || 0) + 1;
        if (aborters[kind]) aborters[kind].abort();
        var c = typeof AbortController !== 'undefined' ? new AbortController() : null;
        aborters[kind] = c;
        return { kind: kind, id: seq[kind], signal: c ? c.signal : undefined };
    }
    function current(req) { return seq[req.kind] === req.id; }
    function cancel(kind) {
        seq[kind] = (seq[kind] || 0) + 1;
        if (aborters[kind]) aborters[kind].abort();
        aborters[kind] = null;
    }

    function token() {
        var t = form.querySelector('input[name="__RequestVerificationToken"]');
        return t ? t.value : '';
    }

    function newRequestId() {
        if (window.crypto && typeof window.crypto.randomUUID === 'function') return window.crypto.randomUUID();
        var b = new Uint8Array(16);
        window.crypto.getRandomValues(b);
        b[6] = (b[6] & 0x0f) | 0x40; b[8] = (b[8] & 0x3f) | 0x80;
        var h = Array.prototype.map.call(b, function (x) { return ('0' + x.toString(16)).slice(-2); }).join('');
        return h.slice(0, 8) + '-' + h.slice(8, 12) + '-' + h.slice(12, 16) + '-' + h.slice(16, 20) + '-' + h.slice(20);
    }
    // Tek seferlik gönderim kimliği: aynı seçimin tekrar gönderimi (çift tıklama, yanıt kaybı) sunucuda
    // ikinci kayıt açmaz. Seçim (tarih/kişi/oda/hizmet) değişince yenilenir.
    function resetRequestId() { els.clientRequestId.value = newRequestId(); }
    resetRequestId();

    // ===== TARİH / KİŞİ =====
    function paramsKey() {
        return [els.checkIn.value, els.checkOut.value, state.adults, state.children, (childAges() || []).join(',')].join('|');
    }

    // 03.10.2026 (3.2/K4): her çocuk için yaş seçici (child-ages.js, name="ChildAges" formla gider).
    var childAgesEl = $('rwChildAges');
    function renderChildAges(values) {
        if (!childAgesEl || !window.ChildAges) return;
        window.ChildAges.render(childAgesEl, state.children, cfg.childAges, values, function () { onParamsChanged(); },
            { selectClass: 'form-select rw-input', labelClass: 'rw-label' });
    }
    // Seçili yaşlar; eksik seçim varsa null.
    function childAges() {
        if (!childAgesEl || !window.ChildAges) return [];
        return window.ChildAges.read(childAgesEl);
    }

    function validateDates(show) {
        var ci = parseDate(els.checkIn.value), co = parseDate(els.checkOut.value);
        var today = parseDate(cfg.today), max = parseDate(cfg.maxDate);
        var err = '';
        if (!ci || !co) err = S.pickDates;
        else if (ci < today || ci > max || co <= ci) err = S.invalidRange;
        if (show) {
            els.datesError.textContent = err;
            [els.checkIn, els.checkOut].forEach(function (i) { i.setAttribute('aria-invalid', err ? 'true' : 'false'); });
        }
        return !err;
    }

    function updateDatesHelp() {
        var ci = parseDate(els.checkIn.value), co = parseDate(els.checkOut.value);
        if (ci && co && co > ci) {
            els.datesHelp.textContent = fmt(S.nightsSummary, dayDiff(ci, co), fmtDate(ci), fmtDate(co));
        } else {
            els.datesHelp.textContent = '';
        }
    }

    function syncCounters() {
        els.guestCount.value = state.adults;
        els.childCount.value = state.children;
        els.adultsValue.textContent = state.adults;
        if (els.childrenValue) els.childrenValue.textContent = state.children;
        document.querySelectorAll('.rw-counter-btn').forEach(function (b) {
            var which = b.dataset.counter, delta = parseInt(b.dataset.delta, 10);
            var v = which === 'adults' ? state.adults : state.children;
            var min = which === 'adults' ? 1 : 0;
            var max = which === 'adults' ? cfg.maxGuests : cfg.maxChildren;
            b.disabled = delta < 0 ? v <= min : v >= max;
        });
    }

    // Tarih/kişi değişince: arama sonucu, oda seçimi, ek hizmetler ve fiyat teklifi geçersiz.
    function onParamsChanged() {
        calPick = null;
        els.calHint.textContent = '';
        // Süren arama iptal edilir; arama düğmesi yeniden kullanılabilir olmalı (iptal edilen isteğin
        // "finally" bloğu artık güncel olmadığı için düğmeyi açmaz).
        cancel('search'); cancel('select'); cancel('quote');
        setSearchBusy(false);
        var hadSelection = !!state.selection;
        state.search = null;
        state.searchKey = null;
        clearSelection();
        state.maxStep = 0;
        updateDatesHelp();
        els.datesError.textContent = '';
        els.searchStatus.textContent = '';
        hideAlert();
        renderSummary();
        renderProgress();
        if (hadSelection) announce(S.selectionCleared);
        if (calendarOpen) { renderCalendar(); }
    }

    function clearSelection() {
        state.selection = null;
        state.verified = false;
        state.selectedExtras = {};
        state.roomExtras = {};
        state.extraAmounts = {};
        state.roomPolicies = {};
        state.policy = null;
        writeRoomInputs();
        writeExtraInputs();
        invalidateQuote();
        resetRequestId();
    }

    function invalidateQuote() {
        cancel('quote');
        if (quoteTimer) { clearTimeout(quoteTimer); quoteTimer = null; }
        state.quote = null;
        state.quoteState = 'none';
        state.quoteError = '';
        state.priceConfirmPending = false;
        els.expectedTotal.value = '';
        els.priceConfirm.hidden = true;
        if (els.priceConfirmCheck) els.priceConfirmCheck.checked = false;
    }

    document.querySelectorAll('.rw-counter-btn').forEach(function (b) {
        b.addEventListener('click', function () {
            var delta = parseInt(b.dataset.delta, 10);
            if (b.dataset.counter === 'adults') state.adults = Math.min(cfg.maxGuests, Math.max(1, state.adults + delta));
            else { state.children = Math.min(cfg.maxChildren, Math.max(0, state.children + delta)); renderChildAges(); }
            syncCounters();
            onParamsChanged();
            // Sınıra gelince düğme devre dışı kalır; odak kaybolmasın.
            if (b.disabled) {
                var other = b.parentElement.querySelector('.rw-counter-btn:not([disabled])');
                if (other) other.focus();
            }
        });
    });

    els.checkIn.addEventListener('change', function () {
        var ci = parseDate(els.checkIn.value), co = parseDate(els.checkOut.value);
        if (ci) {
            els.checkOut.min = iso(addDays(ci, 1));
            if (!co || co <= ci) els.checkOut.value = iso(addDays(ci, 1));
        }
        onParamsChanged();
    });
    els.checkOut.addEventListener('change', onParamsChanged);
    renderChildAges(cfg.childAgesPrefill || []);

    // ===== ADIMLAR =====
    function stepAllowed(n) {
        if (n <= 0) return true;
        if (n === 1) return !!state.search && state.searchKey === paramsKey();
        if (n === 2 || n === 3) return stepAllowed(1) && !!state.selection && state.verified && state.quoteState === 'ok';
        if (n === 4) return stepAllowed(3) && guestValid(false);
        return false;
    }

    // Adımın ana eylemi (Ara / Devam / Gönder): alt bar ve özetteki düğme bunu tetikler.
    function panelPrimary() {
        return document.querySelector('.rw-panel[data-panel="' + state.step + '"] [data-primary]');
    }
    function runPanelPrimary() {
        var primary = panelPrimary();
        if (primary && !primary.disabled) primary.click();
    }

    // Ek hizmet adımı: seçili odalarda hizmet yoksa görünmez ve akışta atlanır. Doğrulanmış seçim yokken otel geneli geçerli.
    function extrasStepVisible() {
        if (!state.selection || !state.verified) return cfg.hasExtras === true;
        return state.selection.rooms.some(function (r) { return (state.roomExtras[r.id] || []).length > 0; });
    }

    function renderProgress() {
        var showExtras = extrasStepVisible();
        var number = 0;
        stepButtons.forEach(function (b, i) {
            var hidden = i === 2 && !showExtras;
            b.closest('.rw-step-item').hidden = hidden;
            if (!hidden) b.querySelector('.rw-step-digit').textContent = ++number;
            var reachable = i <= state.maxStep && stepAllowed(i);
            var done = i < state.step && reachable;
            b.disabled = !reachable;
            b.classList.toggle('is-current', i === state.step);
            b.classList.toggle('is-done', done);
            b.classList.toggle('is-locked', !reachable && i !== state.step);
            if (i === state.step) b.setAttribute('aria-current', 'step'); else b.removeAttribute('aria-current');
            var st = b.querySelector('.rw-step-state');
            if (st) st.textContent = i === state.step ? S.stepCurrent : (done ? S.stepDone : (!reachable ? S.stepLocked : ''));
        });
        // "Devam": sonraki adımın önkoşulu sağlanınca açılır. Misafir bilgisi adımında düğme açık
        // kalır; tıklanınca eksik alanlar gösterilir ve odak ilk hatalı alana taşınır.
        panels.forEach(function (p, i) {
            var next = p.querySelector('[data-next]');
            if (next) next.disabled = i === 3 ? !stepAllowed(3) : !stepAllowed(i + 1);
            // Etiket sonraki adımı söyler (oda seçiminden sonra ek hizmet adımı odaya göre atlanabilir).
            var label = next && next.querySelector('.rw-btn-label');
            if (label) label.textContent = Text.nextLabel(i, showExtras, '', S);
        });
        updateActionBars();
    }

    function goToStep(n, opts) {
        opts = opts || {};
        if (n < 0 || n >= STEP_COUNT) return;
        if (n === 2 && !extrasStepVisible()) n = state.step > 2 ? 1 : 3;
        if (n > 0 && !stepAllowed(n)) return;
        state.step = n;
        state.maxStep = Math.max(state.maxStep, n);
        panels.forEach(function (p, i) { p.hidden = i !== n; });
        if (n === 2) renderExtras();
        if (n === 4) { renderReview(); updateSubmitLabel(); }
        closeMobileSummary();
        renderProgress();
        if (opts.push !== false) pushHistory(n);
        if (opts.focus !== false) {
            var h = $('rwH' + n);
            if (h) {
                h.focus({ preventScroll: true });
                window.scrollTo({ top: 0, behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
            }
        }
    }

    stepButtons.forEach(function (b) {
        b.addEventListener('click', function () { goToStep(parseInt(b.dataset.step, 10)); });
    });
    document.querySelectorAll('[data-back]').forEach(function (b) {
        b.addEventListener('click', function () { goToStep(parseInt(b.dataset.back, 10) - 1); });
    });
    document.querySelectorAll('[data-next]').forEach(function (b) {
        b.addEventListener('click', function () {
            var from = parseInt(b.dataset.next, 10);
            if (from === 3 && !guestValid(true)) { focusFirstError(); return; }
            goToStep(from + 1);
        });
    });

    // ===== TARAYICI GERİ/İLERİ =====
    // Adımlar tarayıcı geçmişine girer; geri tuşu bir önceki adıma döner. Geçmişte kalan bir adım artık
    // geçerli değilse (ör. tarih değişti) erişilebilen en ileri adıma gidilir. URL'de yalnız arama
    // parametreleri (tarih/kişi) tutulur — kişisel bilgi asla.
    function pushHistory(n) {
        try { history.pushState({ rwStep: n }, '', location.href); } catch (_) { }
    }
    window.addEventListener('popstate', function (e) {
        var n = e.state && typeof e.state.rwStep === 'number' ? e.state.rwStep : 0;
        while (n > 0 && !stepAllowed(n)) n--;
        goToStep(n, { push: false });
    });
    try { history.replaceState({ rwStep: 0 }, '', location.href); } catch (_) { }

    function writeSearchParamsToUrl() {
        try {
            var u = new URL(location.href);
            u.searchParams.set('checkIn', els.checkIn.value);
            u.searchParams.set('checkOut', els.checkOut.value);
            u.searchParams.set('guests', String(state.adults));
            if (state.children > 0) u.searchParams.set('children', String(state.children)); else u.searchParams.delete('children');
            var ages = childAges();
            if (state.children > 0 && ages) u.searchParams.set('childAges', ages.join(',')); else u.searchParams.delete('childAges');
            history.replaceState(history.state, '', u.toString());
            document.querySelectorAll('.rw-lang-link').forEach(function (a) {
                var lu = new URL(a.href, location.href);
                lu.search = u.search;
                a.href = lu.pathname + lu.search;
            });
        } catch (_) { }
    }

    // ===== 1) ARAMA =====
    async function runSearch(opts) {
        opts = opts || {};
        hideAlert();
        if (!validateDates(true)) { els.checkIn.focus(); return; }
        var ages = childAges();
        if (state.children > 0 && !ages) {
            // Fiyat yaşa göre değiştiği için yaşlar seçilmeden arama yapılmaz.
            showSearchError(cfg.childAges ? cfg.childAges.agesRequired : '');
            var empty = childAgesEl ? Array.prototype.filter.call(childAgesEl.querySelectorAll('select[data-child-age]'), function (s) { return !s.value; }) : [];
            if (empty.length) empty[0].focus();
            return;
        }

        var key = paramsKey();
        var req = begin('search');
        setSearchBusy(true);
        els.searchStatus.textContent = S.searching;

        try {
            var q = '?checkIn=' + encodeURIComponent(els.checkIn.value) +
                '&checkOut=' + encodeURIComponent(els.checkOut.value) +
                '&guestCount=' + state.adults + '&childCount=' + state.children +
                (state.children > 0 ? '&childAges=' + encodeURIComponent(ages.join(',')) : '');
            var res = await Failure.net(fetch(urls.search + q, { signal: req.signal, headers: { 'Accept': 'application/json' } }));
            if (!current(req)) return;
            if (res.status === 429) { showSearchError(S.tooMany); return; }
            var data = await Failure.net(res.json());
            if (!current(req) || key !== paramsKey()) return;

            if (data.status === 'invalid') { showSearchError(data.error || S.invalidRange); return; }

            state.search = data;
            state.searchKey = key;
            // Yenilenen aramada artık sunulmayan oda ya da plan varsa seçim düşer.
            if (state.selection && !state.selection.rooms.every(function (r) {
                var card = findCard(r.id);
                return card && !ruleNote(card) && (!r.ratePlanId || ((data.ratePlans || []).some(function (p) { return p.id === r.ratePlanId; }) && planOffered(card, String(r.ratePlanId))));
            })) clearSelection();
            state.filters = {};
            state.planFilter = 'all';
            state.budget = null;
            els.searchStatus.textContent = '';
            writeSearchParamsToUrl();
            renderRooms();
            renderSummary();
            goToStep(1, { focus: opts.focus !== false });
            handlePreselect();
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (current(req)) showSearchError(failText(err, S.networkError, 'search'));
        } finally {
            if (current(req)) setSearchBusy(false);
        }
    }

    function setSearchBusy(on) {
        els.searchBtn.disabled = on;
        els.searchBtn.setAttribute('aria-busy', on ? 'true' : 'false');
        var label = els.searchBtn.querySelector('.rw-btn-label');
        if (on) {
            label.dataset.idle = label.dataset.idle || label.innerHTML;
            label.innerHTML = '<span class="spinner-border spinner-border-sm me-2" aria-hidden="true"></span>' + esc(S.searching);
        } else if (label.dataset.idle) {
            label.innerHTML = label.dataset.idle;
        }
        updateActionBars();
    }

    function showSearchError(msg) {
        els.searchStatus.textContent = '';
        setSearchBusy(false);
        showAlert(msg || S.searchError, { retry: function () { runSearch(); } });
    }

    els.searchBtn.addEventListener('click', function () { runSearch(); });

    // ===== 2) ODALAR =====
    // Misafir odaları tek tek ekler: müsait bütün odalar tek listededir, her odanın kendi fiyat planı ve kişi dağılımı
    // vardır. Kart fiyatı bilgi amaçlıdır (sunucunun planPrices'ı); seçimden sonra tutar /Reservation/Quote'tan gelir.
    function allCards() {
        return state.search ? (state.search.singleRooms || []).concat(state.search.partialRooms || []) : [];
    }
    function findCard(id) {
        return allCards().find(function (r) { return r.id === id; }) || null;
    }
    function selectedRoom(id) {
        return state.selection ? state.selection.rooms.find(function (r) { return r.id === id; }) || null : null;
    }
    function quoteRoom(id) {
        if (state.quoteState !== 'ok' || !state.quote) return null;
        return (state.quote.rooms || []).find(function (x) { return x.roomId === id; }) || null;
    }
    function sum(list, pick) {
        return list.reduce(function (t, x) { return t + (Number(pick(x)) || 0); }, 0);
    }

    function renderRooms() {
        var data = state.search;
        var singles = data.singleRooms || [], all = allCards();
        var ci = parseDate(data.checkIn), co = parseDate(data.checkOut);
        els.roomsContext.textContent = fmt(S.nightsSummary, data.nights, fmtDate(ci), fmtDate(co)) + ' · ' + guestText(data.guestCount, data.childCount);
        els.roomsNotice.hidden = true;

        // Hiçbir oda tek başına sığmıyorsa birlikte yetip yetmediklerine bakılır.
        var open = all.filter(function (r) { return !ruleNote(r); });
        var enough = sum(open, function (r) { return r.capacity; }) >= data.guestCount
            && sum(open, function (r) { return r.maxChildren; }) >= data.childCount;
        if (!all.length || (!singles.length && !enough)) {
            els.singleList.innerHTML = '';
            els.singleList.hidden = true;
            els.toolbar.hidden = true;
            els.filters.hidden = true;
            els.roomsEmpty.hidden = false;
            els.roomsEmpty.innerHTML = '<i class="bi bi-calendar-x" aria-hidden="true"></i><p>' + esc(S.noResults) + '</p>' +
                '<button type="button" class="btn rw-btn-ghost" id="rwChangeDates">' + esc(S.datesLabel) + '</button>';
            $('rwChangeDates').addEventListener('click', function () { goToStep(0); openCalendar(); });
            return;
        }
        els.roomsEmpty.hidden = true;
        els.singleList.hidden = false;
        els.toolbar.hidden = false;

        if (!singles.length) {
            els.roomsNotice.hidden = false;
            els.roomsNotice.textContent = S.splitRoomsNote;
        }

        renderFilters(all);
        renderSingleList();
    }

    els.sort.addEventListener('change', function () { state.sort = els.sort.value; renderSingleList(); });
    document.querySelectorAll('[data-layout]').forEach(function (b) {
        b.addEventListener('click', function () {
            state.layout = b.dataset.layout;
            document.querySelectorAll('[data-layout]').forEach(function (x) { x.setAttribute('aria-pressed', x === b ? 'true' : 'false'); });
            els.singleList.classList.toggle('rw-layout-grid', state.layout === 'grid');
            els.singleList.classList.toggle('rw-layout-list', state.layout !== 'grid');
        });
    });

    // Özellik filtreleri yalnız sonuçları gerçekten ayıran özelliklerden kurulur: bütün sonuçlarda olan ya da
    // hiçbirinde olmayan özellik filtre olarak gösterilmez.
    function renderFilters(cards) {
        var defs = [];
        function consider(key, label, icon, test) {
            var n = cards.filter(test).length;
            if (n > 0 && n < cards.length) defs.push({ key: key, label: label, icon: icon, test: test });
        }
        consider('breakfast', S.breakfastIncluded, 'bi-cup-hot', function (r) { return r.breakfastOption !== undefined ? r.breakfastOption : r.includesBreakfast; });
        var amen = {};
        cards.forEach(function (r) { (r.amenities || []).forEach(function (a) { amen[a.key] = a; }); });
        Object.keys(amen).forEach(function (k) {
            consider('a:' + k, amen[k].name, amen[k].icon, function (r) { return (r.amenities || []).some(function (a) { return a.key === k; }); });
        });
        filterDefs = defs;
        els.filterChips.innerHTML = defs.map(function (d, i) {
            return '<label class="rw-chip"><input type="checkbox" data-filter="' + i + '"' + (state.filters[d.key] ? ' checked' : '') + ' />' +
                '<i class="' + esc(d.icon.indexOf('bi') === 0 ? 'bi ' + d.icon : d.icon) + '" aria-hidden="true"></i><span>' + esc(d.label) + '</span></label>';
        }).join('');
        els.filterChips.querySelectorAll('input[data-filter]').forEach(function (inp) {
            inp.addEventListener('change', function () {
                var d = filterDefs[parseInt(inp.dataset.filter, 10)];
                if (inp.checked) state.filters[d.key] = true; else delete state.filters[d.key];
                renderSingleList();
            });
        });
        renderPlanFilter();
        renderBudget();
        els.filters.hidden = !defs.length && els.planFilterWrap.hidden && els.budgetWrap.hidden;
    }
    var filterDefs = [];

    function renderPlanFilter() {
        var plans = state.search.ratePlans || [];
        els.planFilterWrap.hidden = !plans.length;
        if (!plans.length) { state.planFilter = 'all'; return; }
        els.planFilter.innerHTML = '<option value="all">' + esc(S.filterPlanAll) + '</option>' +
            '<option value="std">' + esc(state.search.standardPlanName) + '</option>' +
            plans.map(function (p) { return '<option value="' + p.id + '">' + esc(p.name) + '</option>'; }).join('');
        els.planFilter.value = state.planFilter;
    }

    // Bütçe, kartta görünen konaklama toplamına uygulanır; plan filtresi değişince sınırlar yeniden hesaplanır.
    var BUDGET_STEP = 100;
    function renderBudget() {
        var prices = allCards().filter(function (r) { return !ruleNote(r); }).map(filteredPrice);
        var min = prices.length ? Math.floor(Math.min.apply(null, prices) / BUDGET_STEP) * BUDGET_STEP : 0;
        var max = prices.length ? Math.ceil(Math.max.apply(null, prices) / BUDGET_STEP) * BUDGET_STEP : 0;
        els.budgetWrap.hidden = min >= max;
        if (min >= max) { state.budget = null; return; }
        els.budget.min = min;
        els.budget.max = max;
        els.budget.step = BUDGET_STEP;
        if (state.budget !== null && state.budget >= max) state.budget = null;
        els.budget.value = state.budget === null ? max : Math.max(min, state.budget);
        els.budgetValue.textContent = state.budget === null ? S.filterBudgetAny : money(state.budget);
    }
    els.planFilter.addEventListener('change', function () {
        state.planFilter = els.planFilter.value;
        renderBudget();
        renderSingleList();
    });
    els.budget.addEventListener('input', function () {
        var v = parseInt(els.budget.value, 10);
        state.budget = v >= parseInt(els.budget.max, 10) ? null : v;
        els.budgetValue.textContent = state.budget === null ? S.filterBudgetAny : money(state.budget);
        renderSingleList();
    });

    function visibleCards() {
        var active = filterDefs.filter(function (d) { return state.filters[d.key]; });
        // Seçili oda filtreye takılsa da listede kalır: misafir onu kartından çıkarabilmeli.
        var list = allCards().filter(function (r) {
            if (selectedRoom(r.id)) return true;
            if (state.budget !== null && filteredPrice(r) > state.budget) return false;
            var fp = filterPlanValue();
            if (fp && !planOffered(r, fp)) return false;
            return active.every(function (d) { return d.test(r); });
        });
        if (state.sort === 'price-asc') list.sort(function (a, b) { return cardPrice(a) - cardPrice(b); });
        else if (state.sort === 'price-desc') list.sort(function (a, b) { return cardPrice(b) - cardPrice(a); });
        return list;
    }

    function renderSingleList() {
        var list = visibleCards();
        els.resultCount.textContent = Text.resultCount(list.length, S);
        if (!allCards().length) { els.singleList.innerHTML = ''; return; }
        if (!list.length) {
            els.singleList.innerHTML = '<div class="rw-empty"><p>' + esc(S.filtersCleared) + '</p>' +
                '<button type="button" class="btn rw-btn-ghost" id="rwClearFilters">' + esc(S.clearFilters) + '</button></div>';
            $('rwClearFilters').addEventListener('click', function () {
                state.filters = {};
                state.planFilter = 'all';
                state.budget = null;
                els.filterChips.querySelectorAll('input').forEach(function (i) { i.checked = false; });
                renderPlanFilter();
                renderBudget();
                renderSingleList();
            });
            return;
        }
        var nights = state.search.nights;
        var cards = Rooms.groupCards(list, state.search.roomGroups);
        if (state.sort === 'name') cards.sort(function (a, b) { return a.name.localeCompare(b.name, lang); });
        els.singleList.replaceChildren.apply(els.singleList, cards.map(function (group) { return roomCard(group, nights); }));
        syncRoomCards();
    }

    // ===== FİYAT PLANLARI (06.10.2026, Faz 6.8c) =====
    // Plan varsa oda, kartındaki plan işaretlenerek seçilir (ayrı "Odayı seç" düğmesi yok). Her odanın planı kendinedir.
    function hasPlans() {
        return !!(state.search && (state.search.ratePlans || []).length);
    }
    function planValue(room) {
        return room.ratePlanId ? String(room.ratePlanId) : '';
    }
    // Plan filtresi: null = hepsi, '' = Standart, aksi halde plan numarası.
    function filterPlanValue() {
        if (state.planFilter === 'all') return null;
        return state.planFilter === 'std' ? '' : state.planFilter;
    }
    // Plan bu odada sunuluyor mu (sunucu, Standart'la aynı öğünün pahalı kopyasını planPrices'a koymaz).
    function planOffered(r, value) {
        return !value || (r.planPrices || []).some(function (x) { return String(x.id) === value; });
    }
    // Pansiyon rozeti: planın tipi, boşsa odanın Standart tipi. Ad plan adıyla aynıysa rozet yerine kısa öğün açıklaması
    // ("Kahvaltı ve akşam yemeği") yazılır.
    function boardBadge(r, board, planName) {
        var code = board || r.standardBoard;
        var name = code && state.search.boardNames ? state.search.boardNames[code] : null;
        if (!name) return '';
        if (String(name).trim().toLowerCase() === String(planName || '').trim().toLowerCase()) {
            var desc = state.search.boardDescriptions ? state.search.boardDescriptions[code] : null;
            return desc ? '<span class="rw-plan-note" data-board-desc="' + esc(code) + '">' + esc(desc) + '</span>' : '';
        }
        return '<span class="rw-plan-board" data-board="' + esc(code) + '"><i class="bi ' + boardIcon(code) + '" aria-hidden="true"></i>' + esc(name) + '</span>';
    }
    function boardIcon(code) {
        return code === 'bed_and_breakfast' ? 'bi-cup-hot' : code === 'half_board' || code === 'full_board' ? 'bi-egg-fried'
            : code === 'all_inclusive' ? 'bi-stars' : 'bi-door-closed';
    }
    function planTotal(r, value) {
        if (!value) return r.totalPrice;
        var found = (r.planPrices || []).find(function (x) { return String(x.id) === value; });
        return found ? found.total : r.totalPrice;
    }
    // Filtreye göre kartın fiyatı (seçim hesaba katılmaz).
    function filteredPrice(r) {
        return planTotal(r, filterPlanValue() || '');
    }
    // Seçili odada tutar teklifin oda + çocuk bedelidir; kişi sayısı aramadakinden farklı olabilir.
    function cardPrice(r) {
        var q = quoteRoom(r.id);
        if (q) return q.roomPrice + (q.childFee || 0);
        var sel = selectedRoom(r.id);
        return sel ? planTotal(r, planValue(sel)) : filteredPrice(r);
    }
    // Plan yüzdesi oda ve çocuk bedeline aynı oranda işlediği için diğer planların fiyatı tekliften oranlanır.
    function planRowPrice(r, value) {
        var q = quoteRoom(r.id), sel = selectedRoom(r.id);
        if (!q || !sel) return planTotal(r, value);
        var currentTotal = planTotal(r, planValue(sel));
        return currentTotal > 0 ? cardPrice(r) * planTotal(r, value) / currentTotal : planTotal(r, value);
    }
    function pct(v) {
        var locale = lang === 'ar' ? 'ar-SA' : (lang === 'en' ? 'en-US' : 'tr-TR');
        return Number(v).toLocaleString(locale, { maximumFractionDigits: 2 });
    }
    function planOptions(r) {
        var plans = (state.search && state.search.ratePlans) || [];
        if (!plans.length) return '';
        var key = 'r' + r.id;
        var sel = selectedRoom(r.id);
        var current = sel ? planValue(sel) : null;
        var filter = filterPlanValue();
        var opts = [{ value: '', name: state.search.standardPlanName, note: S.planStandardTerms, board: null }]
            .concat(plans.filter(function (p) { return planOffered(r, String(p.id)); }).map(function (p) {
                var notes = [];
                if (p.nonRefundable) notes.push(S.planNonRefundable);
                if (p.adjustmentPercent < 0) notes.push(fmt(S.planDiscount, pct(-p.adjustmentPercent)));
                else if (p.adjustmentPercent > 0) notes.push(fmt(S.planSurcharge, pct(p.adjustmentPercent)));
                if (!p.nonRefundable) notes.push(S.planStandardTerms);
                return { value: String(p.id), name: p.name, note: notes.join(' · '), board: p.board, includes: p.note };
            }))
            .filter(function (o) { return filter === null || o.value === filter || o.value === current; });
        return '<fieldset class="rw-plans"><legend class="rw-plans-title">' + esc(S.planChoose) + '</legend>' +
            opts.map(function (o) {
                var id = 'rwPlan-' + key + '-' + (o.value || 'std');
                var on = o.value === current;
                return '<label class="rw-plan' + (on ? ' is-checked' : '') + '" for="' + id + '">' +
                    '<input type="radio" class="form-check-input" name="rwPlan-' + key + '" id="' + id + '" value="' + esc(o.value) + '" data-plan="' + r.id + '"' + (on ? ' checked' : '') + ' />' +
                    '<span class="rw-plan-text"><span class="rw-plan-name">' + esc(o.name) + '</span>' + boardBadge(r, o.board, o.name) +
                    (o.includes ? '<span class="rw-plan-note" data-plan-includes>' + esc(o.includes) + '</span>' : '') +
                    '<span class="rw-plan-note">' + esc(o.note) + '</span></span>' +
                    '<span class="rw-plan-price" data-plan-row="' + esc(o.value) + '">' + money(planRowPrice(r, o.value)) + '</span></label>';
            }).join('') + '</fieldset>';
    }
    // Kartta plan işaretlendi: oda zaten seçiliyse yalnız planı değişir, değilse oda bu planla eklenir.
    function chooseCardPlan(id, value) {
        var room = selectedRoom(id);
        if (!room) { addRoom(id, value); return; }
        room.ratePlanId = value ? parseInt(value, 10) : null;
        writeRoomInputs();
        resetRequestId();
        if (state.verified) requestQuoteSoon(); else renderSummary();
    }

    function groupPlanChoices(r) {
        if (!hasPlans()) return '';
        var filter = filterPlanValue();
        var choices = (state.search.ratePlans || []).filter(function (p) {
            return planOffered(r, String(p.id)) && (filter === null || String(p.id) === filter);
        }).map(function (p) {
            return '<option value="' + p.id + '">' + esc(p.name) + ' · ' + esc(money(planTotal(r, String(p.id)))) + '</option>';
        });
        if (!filter) choices.unshift('<option value="">' + esc(state.search.standardPlanName) + ' · ' + esc(money(r.totalPrice)) + '</option>');
        return '<label class="guest-room-card-control">' + esc(S.planChoose) +
            '<select class="form-select" data-group-plan>' + choices.join('') + '</select></label>';
    }

    function roomCard(group, nights) {
        var r = group.members[0], grouped = group.members.length > 1;
        var card = $('rwRoomCardTemplate').content.firstElementChild.cloneNode(true);
        var part = function (name) { return card.querySelector('[data-card-' + name + ']'); };
        var name = part('name');
        card.roomGroup = group;
        card.dataset.roomId = r.id;
        name.id = 'rwRoomName' + r.id;
        card.setAttribute('aria-labelledby', name.id);
        name.textContent = group.name;
        if (r.image) {
            var image = part('image');
            image.src = r.image.src;
            image.srcset = r.image.srcset;
            image.alt = r.image.alt;
            image.hidden = false;
            part('placeholder').hidden = true;
        }
        part('breakfast').hidden = !r.includesBreakfast;
        part('taxes').hidden = !r.includesTaxes;
        var facts = part('facts');
        facts.textContent = r.facts || '';
        facts.title = facts.textContent;
        facts.hidden = !facts.textContent;
        part('capacity').textContent = r.capacityLabel;
        if (grouped) {
            part('count').textContent = fmt(S.typeAvailability, Text.resultCount(group.members.length, S));
            part('count').hidden = false;
        }
        var amenities = r.amenities || [];
        part('amenities').hidden = !amenities.length;
        part('amenities').innerHTML = amenities.slice(0, 3).map(function (a) {
            return '<li title="' + esc(a.name) + '"><i class="' + esc(a.icon) +
                '" aria-hidden="true"></i><span class="visually-hidden">' + esc(a.name) + '</span></li>';
        }).join('') + (amenities.length > 3 ? '<li>+' + (amenities.length - 3) + '</li>' : '');
        var note = part('note');
        note.textContent = ruleNote(r) || ((r.capacity < state.search.guestCount || r.maxChildren < state.search.childCount)
            ? fmt(S.partialRoomNote, r.capacity) : '');
        note.hidden = !note.textContent;
        part('stay').textContent = ' · ' + fmt(S.totalFor, nights);
        card.querySelector('[data-room-info]').dataset.roomInfo = r.id;
        var action = part('action');
        if (!ruleNote(r)) {
            if (grouped) {
                var quantity = state.search.guestCount > 1 && state.search.maxRooms > 1
                    ? '<label class="guest-room-card-control"><span data-group-quantity-label></span>' +
                      '<select class="form-select" data-group-quantity></select></label>' : '';
                action.innerHTML = '<div data-group-plan-box>' + groupPlanChoices(r) + '</div>' +
                    '<button type="button" class="guest-room-card-primary" data-group-select></button>' + quantity;
            } else if (hasPlans()) {
                action.innerHTML = planOptions(r) + '<button type="button" class="rw-link-btn rw-room-remove" data-remove-room="' + r.id +
                    '" hidden>' + esc(S.removeRoom) + '</button>';
            } else {
                action.innerHTML = '<button type="button" class="guest-room-card-primary" data-select-room="' + r.id + '"></button>';
            }
        }
        return card;
    }

    function setGroupQuantity(card, quantity) {
        var group = card.roomGroup;
        var plan = card.querySelector('[data-group-plan]');
        var result = Rooms.planQuantity(group.members, state.selection ? state.selection.rooms : [], quantity, {
            plan: plan ? plan.value : filterPlanValue(),
            limit: state.search.maxRooms, adults: state.search.guestCount, children: state.search.childCount
        });
        if (result.refusal) {
            syncRoomCards();
            showAlert(refusalText(result.refusal));
            return;
        }
        replaceRooms(result.rooms);
    }

    els.singleList.addEventListener('click', function (event) {
        var button = event.target.closest('button');
        if (!button) return;
        if (button.dataset.selectRoom) {
            var id = Number(button.dataset.selectRoom);
            if (selectedRoom(id)) removeRoom(id); else addRoom(id, '');
        } else if (button.dataset.removeRoom) {
            removeRoom(Number(button.dataset.removeRoom));
        } else if (button.dataset.roomInfo) {
            openRoomInfo(Number(button.dataset.roomInfo), button);
        } else if (button.hasAttribute('data-group-select')) {
            var card = button.closest('[data-room-card]');
            setGroupQuantity(card, card.roomGroup.members.some(function (room) { return selectedRoom(room.id); }) ? 0 : 1);
        }
    });
    els.singleList.addEventListener('change', function (event) {
        var input = event.target;
        var card = input.closest('[data-room-card]');
        if (input.hasAttribute('data-group-quantity')) setGroupQuantity(card, Number(input.value));
        else if (input.hasAttribute('data-group-plan')) syncRoomCards();
        else if (input.dataset.plan && input.checked) chooseCardPlan(Number(input.dataset.plan), input.value);
    });

    // ===== KİŞİ DAĞILIMI =====
    // Odaların toplamı aranan kişiyle aynı olmadan teklif istenmez ve devam edilemez; sunucu aynı kuralı yeniden denetler.
    function occupancyMessage() {
        var sel = state.selection;
        if (!sel || !state.search) return '';
        var adults = state.search.guestCount, children = state.search.childCount;
        if (sum(sel.rooms, function (r) { return r.capacity; }) < adults || sum(sel.rooms, function (r) { return r.maxChildren; }) < children)
            return fmt(S.needMoreRooms, adults, children);
        if (sum(sel.rooms, function (r) { return r.guestCount; }) !== adults || sum(sel.rooms, function (r) { return r.childCount; }) !== children)
            return fmt(S.occupancyMismatch, adults, children);
        return '';
    }

    // Oda çıkınca boşta kalan kişiler kalan odaların boş yerlerine yazılır.
    function redistributeGuests(rooms) {
        var restAdults = state.search.guestCount - sum(rooms, function (r) { return r.guestCount; });
        var restChildren = state.search.childCount - sum(rooms, function (r) { return r.childCount; });
        rooms.forEach(function (r) {
            var a = Math.min(Math.max(0, restAdults), r.capacity - r.guestCount);
            r.guestCount += a; restAdults -= a;
            var c = Math.min(Math.max(0, restChildren), r.maxChildren - r.childCount);
            r.childCount += c; restChildren -= c;
        });
    }

    function occupancySelect(room, field, label, min, max) {
        var id = 'rwOcc-' + field + '-' + room.id;
        var options = '';
        for (var v = min; v <= max; v++) options += '<option value="' + v + '"' + (v === room[field] ? ' selected' : '') + '>' + v + '</option>';
        return '<div class="rw-occ-field"><label class="rw-label" for="' + id + '">' + esc(label) + '</label>' +
            '<select class="form-select form-select-sm" id="' + id + '" data-occ="' + field + '" data-occ-room="' + room.id + '">' + options + '</select></div>';
    }

    function occupancyHtml(room) {
        var html = '';
        if (state.selection.rooms.length > 1) {
            html += '<div class="rw-occ-fields">' + occupancySelect(room, 'guestCount', S.roomAdults, 1, room.capacity);
            if (state.search.childCount > 0 && room.maxChildren > 0) html += occupancySelect(room, 'childCount', S.roomChildren, 0, room.maxChildren);
            html += '</div>';
        }
        var message = occupancyMessage();
        if (message) html += '<p class="rw-occ-msg" role="alert">' + esc(message) + '</p>';
        return html;
    }

    els.singleList.addEventListener('change', function (e) {
        var field = e.target.dataset ? e.target.dataset.occ : null;
        if (!field) return;
        var room = selectedRoom(parseInt(e.target.dataset.occRoom, 10));
        if (!room) return;
        room[field] = parseInt(e.target.value, 10) || 0;
        writeRoomInputs();
        resetRequestId();
        if (state.verified) requestQuoteSoon(); else renderSummary();
    });

    // Kartlar seçim ve teklife göre güncellenir; değişmeyen blok yeniden yazılmaz, odak açık seçicide kalır.
    function writeBox(box, html) {
        if (!box || box._html === html) return;
        var activeId = document.activeElement && box.contains(document.activeElement) ? document.activeElement.id : null;
        box.innerHTML = html;
        box._html = html;
        if (activeId && $(activeId)) $(activeId).focus();
    }

    function syncRoomCards() {
        els.singleList.querySelectorAll('[data-room-card]').forEach(function (card) {
            var group = card.roomGroup;
            var r = group.members[0];
            var assigned = group.members.filter(function (room) { return selectedRoom(room.id); });
            var grouped = group.members.length > 1;
            var groupPlan = card.querySelector('[data-group-plan]');
            card.classList.toggle('is-selected', assigned.length > 0);
            var b = card.querySelector('[data-select-room], [data-group-select]');
            if (b) b.textContent = assigned.length ? S.removeRoom : S.selectThisRoom;
            var quantity = card.querySelector('[data-group-quantity]');
            if (quantity) {
                var other = (state.selection ? state.selection.rooms.length : 0) - assigned.length;
                var max = Math.min(group.members.length, Math.min(state.search.maxRooms, state.search.guestCount) - other);
                max = Math.max(assigned.length, max);
                if (quantity.options.length !== max + 1) {
                    quantity.replaceChildren();
                    for (var n = 0; n <= max; n++) quantity.add(new Option(n, n));
                }
                quantity.value = String(assigned.length);
                card.querySelector('[data-group-quantity-label]').textContent = fmt(S.typeQuantity, assigned.length, Text.resultCount(group.members.length, S));
                if (assigned.length && document.activeElement === b) quantity.focus();
                b.hidden = assigned.length > 0;
            }
            var groupPlanBox = card.querySelector('[data-group-plan-box]');
            if (groupPlanBox) groupPlanBox.hidden = quantity ? assigned.length >= quantity.options.length - 1 : assigned.length > 0;

            var remove = card.querySelector('[data-remove-room]');
            if (remove) remove.hidden = !assigned.length;
            if (!grouped) {
                var current = assigned.length ? planValue(selectedRoom(r.id)) : null;
                card.querySelectorAll('input[data-plan]').forEach(function (i) {
                    i.checked = i.value === current;
                    i.closest('.rw-plan').classList.toggle('is-checked', i.checked);
                });
                card.querySelectorAll('[data-plan-row]').forEach(function (el) { el.textContent = money(planRowPrice(r, el.dataset.planRow)); });
            }
            var selected = assigned.length ? selectedRoom(assigned[0].id) : null;
            var plan = groupPlan ? groupPlan.value : (selected ? planValue(selected) : filterPlanValue());
            var price = grouped ? planTotal(r, plan) : cardPrice(r);
            card.querySelector('[data-plan-price]').textContent = money(price);
            var p = (state.search.ratePlans || []).find(function (planRow) { return String(planRow.id) === plan; });
            var policy = card.querySelector('[data-card-policy]');
            var policyText = p && p.nonRefundable ? S.planNonRefundable
                : (grouped || !selected ? (state.search.cancellationPolicy || {}).text : summaryPolicyText(r.id));
            policy.textContent = Rooms.firstLine(policyText);
            policy.hidden = !policy.textContent;
            writeBox(card.querySelector('[data-card-assignments]'), assigned.map(function (candidate) {
                var room = selectedRoom(candidate.id);
                return '<div class="guest-room-card-assignment">' +
                    (grouped ? '<strong>' + esc(room.name) + '</strong>' + planOptions(candidate) : '') +
                    occupancyHtml(room) + '</div>';
            }).join(''));
        });
        // Oda penceresi açıksa düğmesi ve tutarı listedeki seçimle birlikte güncellenir.
        if (roomDialogState) renderRoomDialogStay();
    }

    function handlePreselect() {
        if (state.preselectHandled || !cfg.preselectedRoomId) return;
        state.preselectHandled = true;
        var found = (state.search.singleRooms || []).find(function (r) { return r.id === cfg.preselectedRoomId; });
        els.roomsNotice.hidden = false;
        if (found && ruleNote(found)) {
            els.roomsNotice.textContent = ruleNote(found);
        } else if (found) {
            els.roomsNotice.textContent = S.preselectedNote;
            addRoom(cfg.preselectedRoomId, '');
        } else {
            els.roomsNotice.textContent = S.preselectedGone;
        }
    }

    // Oda eklenirse seçimin ne olacağı (listedeki düğme, kartta plan işareti ve oda penceresi aynı kuraldan).
    function planAddRoom(r, plan) {
        return Rooms.planAdd(r, state.selection ? state.selection.rooms : [], {
            plan: plan, limit: state.search.maxRooms, adults: state.search.guestCount, children: state.search.childCount
        });
    }
    function refusalText(code) {
        if (code === 'tooManyRooms') return fmt(S.tooManyRooms, state.search.maxRooms);
        return code === 'noMoreAdults' ? S.noMoreAdults : '';
    }

    // Eklenemiyorsa nedeni döner ('' = eklendi). quiet: uyarı sayfada değil çağıranda (oda penceresi) gösterilir.
    function addRoom(id, plan, opts) {
        var r = findCard(id);
        if (!r || ruleNote(r)) return ruleNote(r) || 'gone';
        var planned = planAddRoom(r, plan);
        if (planned.refusal) {
            var text = refusalText(planned.refusal);
            syncRoomCards(); // işaretlenen plan geri alınır
            if (!(opts && opts.quiet)) showAlert(text);
            return text;
        }
        state.selection = { rooms: planned.rooms };
        applySelection();
        return '';
    }

    function removeRoom(id) {
        if (state.selection) replaceRooms(state.selection.rooms.filter(function (room) { return room.id !== id; }));
    }

    function replaceRooms(rooms) {
        var retained = new Set(rooms.map(function (room) { return room.id; }));
        if (state.selection) state.selection.rooms.forEach(function (room) {
            if (retained.has(room.id)) return;
            delete state.roomExtras[room.id];
            delete state.roomPolicies[room.id];
        });
        if (!rooms.length) {
            cancel('select');
            clearSelection();
            state.maxStep = Math.min(state.maxStep, 1);
            renderSummary();
            renderProgress();
            return;
        }
        redistributeGuests(rooms);
        state.selection = { rooms: rooms };
        applySelection();
    }

    function writeRoomInputs() {
        var rooms = state.selection ? state.selection.rooms : [];
        els.roomId.value = rooms.length ? rooms[0].id : '';
        els.ratePlanId.value = rooms.length && rooms[0].ratePlanId ? String(rooms[0].ratePlanId) : '';
        els.additionalRooms.innerHTML = rooms.slice(1).map(function (r) {
            return '<input type="hidden" name="AdditionalRoomIds" value="' + r.id + '" />';
        }).join('');
        els.roomSelections.innerHTML = rooms.map(function (r, i) {
            var prefix = 'RoomSelections[' + i + '].';
            return '<input type="hidden" name="' + prefix + 'RoomId" value="' + r.id + '" />' +
                '<input type="hidden" name="' + prefix + 'GuestCount" value="' + r.guestCount + '" />' +
                '<input type="hidden" name="' + prefix + 'ChildCount" value="' + r.childCount + '" />' +
                '<input type="hidden" name="' + prefix + 'RatePlanId" value="' + (r.ratePlanId || '') + '" />';
        }).join('');
    }

    // İade edilmez plan peşin ödeme demektir: böyle bir oda varken otelde ödeme sunulmaz (sunucu da reddeder).
    function syncPayOptions() {
        var option = form.querySelector('[data-pay-option="PayAtHotel"]');
        if (!option) return;
        var plans = (state.search && state.search.ratePlans) || [];
        var blocked = !!state.selection && state.selection.rooms.some(function (r) {
            return plans.some(function (p) { return p.id === r.ratePlanId && p.nonRefundable; });
        });
        option.hidden = blocked;
        var input = option.querySelector('input');
        if (blocked && input.checked) {
            input.checked = false;
            document.querySelectorAll('[data-pay-info]').forEach(function (box) { box.hidden = true; });
            updateSubmitLabel();
        }
    }

    function selectionPolicy() {
        var rooms = state.selection.rooms;
        return rooms.length === 1 ? state.roomPolicies[rooms[0].id] : (state.search.cancellationPolicy || null);
    }

    // Oda eklendi ya da çıktı: gizli alanlar kurulur, geçersiz kalan hizmet seçimleri temizlenir, yeni odaların GÜNCEL
    // müsaitliği ve hizmetleri alınır, ardından sunucudan fiyat istenir. Hızlı art arda seçimde eski yanıt yok sayılır.
    async function applySelection() {
        hideAlert();
        var sel = state.selection;
        var ids = sel.rooms.map(function (r) { return r.id; });
        Object.keys(state.selectedExtras).forEach(function (k) {
            if (ids.indexOf(state.selectedExtras[k].roomId) < 0) delete state.selectedExtras[k];
        });
        state.verified = false;
        writeRoomInputs();
        writeExtraInputs();
        invalidateQuote();
        resetRequestId();
        state.quoteState = 'pending';
        state.maxStep = Math.min(state.maxStep, 1);
        renderSummary();
        renderProgress();

        var req = begin('select');
        cancel('quote');
        var missing = sel.rooms.filter(function (r) { return !state.roomExtras[r.id]; });
        var ages = childAges() || [];
        try {
            var responses = await Promise.all(missing.map(function (r) {
                // Koşul (ön ödeme tutarı) kayıttaki gibi odanın çocuk yaşlarıyla çözülür; yaşlar eksikse eski davranış.
                var roomAges = Rooms.childAgesFor(sel.rooms, sel.rooms.indexOf(r), ages);
                var q = '?roomId=' + r.id + '&checkIn=' + encodeURIComponent(els.checkIn.value) +
                    '&checkOut=' + encodeURIComponent(els.checkOut.value) + '&guestCount=' + r.guestCount +
                    (r.childCount > 0 && roomAges ? '&childCount=' + r.childCount + roomAges.map(function (a) { return '&childAges=' + a; }).join('') : '') +
                    '&lang=' + encodeURIComponent(lang);
                return Failure.net(fetch(urls.availability + q, { signal: req.signal })).then(function (res) {
                    if (res.status === 429) throw { tooMany: true };
                    return Failure.net(res.json());
                });
            }));
            if (!current(req)) return;
            var gone = responses.find(function (d) { return !d.available; });
            if (gone) { handleUnavailable(gone.message); return; }
            responses.forEach(function (d, i) {
                state.roomExtras[missing[i].id] = d.extraServices || [];
                state.roomPolicies[missing[i].id] = d.cancellationPolicy || null;
            });
            state.policy = selectionPolicy();
            state.verified = true;
            requestQuote();
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (!current(req)) return;
            state.quoteState = 'error';
            state.quoteError = failText(err, S.networkError, 'select');
            renderSummary();
            renderProgress();
            showAlert(state.quoteError, { retry: applySelection, focus: false });
        }
    }

    // Seçilen oda artık müsait değil (sonradan doldu): seçim temizlenir, arama güncel veriyle yenilenir.
    function handleUnavailable(message) {
        clearSelection();
        state.search = null;
        state.searchKey = null;
        state.maxStep = 0;
        renderSummary();
        renderProgress();
        var text = (S.roomUnavailable || '') + (message ? ' ' + message : '');
        runSearch({ focus: false }).then(function () { showAlert(text); });
    }

    // Seçilen fiyat planı panelden kaldırıldı/pasifleşti: Standart'a dönülür, güncel planlarla arama yenilenir.
    function handlePlanGone() {
        clearSelection();
        state.search = null;
        state.searchKey = null;
        state.maxStep = 0;
        renderSummary();
        renderProgress();
        runSearch({ focus: false }).then(function () { showAlert(S.planGone); });
    }

    // ===== 3) EK HİZMETLER =====
    function writeExtraInputs() {
        // Kesintisiz indis (0, 1, 2…) — bağlayıcı ilk boşlukta durur. Fiyat gönderilmez.
        var list = Object.keys(state.selectedExtras).map(function (k) { return state.selectedExtras[k]; });
        els.extraInputs.innerHTML = list.map(function (x, i) {
            return '<input type="hidden" name="SelectedExtraServices[' + i + '].ExtraServiceId" value="' + x.id + '" />' +
                '<input type="hidden" name="SelectedExtraServices[' + i + '].RoomId" value="' + x.roomId + '" />';
        }).join('');
    }

    function renderExtras() {
        if (!state.selection) { els.extras.innerHTML = ''; return; }
        var multi = state.selection.rooms.length > 1;
        var html = '';
        state.selection.rooms.forEach(function (room) {
            var services = state.roomExtras[room.id] || [];
            if (!services.length) return;
            html += '<fieldset class="rw-card rw-extra-group"><legend class="rw-card-title">' +
                esc(multi ? fmt(S.extrasFor, room.name) : S.extrasLabel) + '</legend>';
            services.forEach(function (s) {
                var key = room.id + ':' + s.id;
                var checked = !!state.selectedExtras[key];
                var idAttr = 'rwEx-' + room.id + '-' + s.id;
                html += '<div class="rw-extra' + (checked ? ' is-checked' : '') + '">' +
                    '<input type="checkbox" class="form-check-input" id="' + idAttr + '" data-extra-key="' + esc(key) + '"' + (checked ? ' checked' : '') + ' aria-describedby="' + idAttr + '-p" />' +
                    '<label for="' + idAttr + '"><span class="rw-extra-name"><i class="' + esc(s.iconClass || 'bi bi-stars') + '" aria-hidden="true"></i>' + esc(s.name) + '</span>' +
                    (s.description ? '<span class="rw-extra-desc">' + esc(s.description) + '</span>' : '') +
                    '<span class="rw-extra-price" id="' + idAttr + '-p" data-extra-amount="' + esc(key) + '">' + esc(extraPriceText(room.id, s)) + '</span></label></div>';
            });
            html += '</fieldset>';
        });
        els.extras.innerHTML = html;
        els.extras.querySelectorAll('input[data-extra-key]').forEach(function (inp) {
            inp.addEventListener('change', function () { onExtraChange(inp.dataset.extraKey, inp.checked); });
        });
    }

    // Bu konaklama tutarı: son fiyat dökümünde (odanın güncel kişi/gece sayısıyla) varsa o, yoksa CheckAvailability'nin
    // aynı sunucu hesabı. Seçilince toplama eklenen tutar budur.
    function extraPriceText(roomId, s) {
        var key = roomId + ':' + s.id;
        var amount = Object.prototype.hasOwnProperty.call(state.extraAmounts, key) ? state.extraAmounts[key] : s.stayAmount;
        return Text.extraPriceLine(s.price, s.pricingType, amount, S, money);
    }

    // Fiyat dökümü geldi: kartlardaki tutarlar güncellenir (liste yeniden kurulmaz, odak kaybolmaz).
    function syncExtraAmounts(data) {
        (data.rooms || []).forEach(function (r) {
            (r.extraOptions || []).forEach(function (o) { state.extraAmounts[r.roomId + ':' + o.id] = o.stayAmount; });
        });
        els.extras.querySelectorAll('[data-extra-amount]').forEach(function (el) {
            var parts = el.dataset.extraAmount.split(':');
            var roomId = parseInt(parts[0], 10), id = parseInt(parts[1], 10);
            var s = (state.roomExtras[roomId] || []).find(function (x) { return x.id === id; });
            if (s) el.textContent = extraPriceText(roomId, s);
        });
    }

    // "Ek hizmet almadan devam et": seçili hizmetler kaldırılır, fiyat yeniden alınır ve misafir bilgilerine geçilir.
    async function skipExtras() {
        if (Object.keys(state.selectedExtras).length > 0) {
            if (quoteTimer) { clearTimeout(quoteTimer); quoteTimer = null; }
            state.selectedExtras = {};
            writeExtraInputs();
            resetRequestId();
            renderExtras();
            await requestQuote();
        }
        if (stepAllowed(3)) goToStep(3);
    }
    if (els.skipExtras) els.skipExtras.addEventListener('click', skipExtras);

    function onExtraChange(key, checked) {
        var parts = key.split(':');
        var roomId = parseInt(parts[0], 10), id = parseInt(parts[1], 10);
        if (checked) state.selectedExtras[key] = { roomId: roomId, id: id };
        else delete state.selectedExtras[key];
        var box = document.querySelector('[data-extra-key="' + key + '"]');
        if (box) box.closest('.rw-extra').classList.toggle('is-checked', checked);
        writeExtraInputs();
        resetRequestId();
        requestQuoteSoon();
    }

    // ===== FİYAT TEKLİFİ =====
    // Art arda hizmet tıklamalarında tek istek (hız sınırını tüketmesin); beklerken ilerleme kapalı.
    var quoteTimer = null;
    function requestQuoteSoon() {
        if (occupancyMessage()) { holdQuote(); return; }
        cancel('quote');
        state.quote = null;
        state.quoteState = 'pending';
        els.expectedTotal.value = '';
        renderSummary();
        renderProgress();
        if (quoteTimer) clearTimeout(quoteTimer);
        quoteTimer = setTimeout(function () { quoteTimer = null; requestQuote(); }, 250);
    }

    // Kişi dağılımı tutmuyor: fiyat alınmaz, devam kapalı kalır; kartta ve özette ne yapılacağı yazar.
    function holdQuote() {
        invalidateQuote();
        renderSummary();
        renderProgress();
        announce(occupancyMessage());
    }

    async function requestQuote() {
        if (!state.selection || !state.verified) return;
        if (occupancyMessage()) { holdQuote(); return; }
        var req = begin('quote');
        state.quote = null;
        state.quoteState = 'pending';
        els.expectedTotal.value = '';
        renderSummary();
        renderProgress();
        try {
            writeExtraInputs();
            var res = await Failure.net(fetch(urls.quote, {
                method: 'POST',
                headers: { 'RequestVerificationToken': token() },
                body: new FormData(form),
                signal: req.signal
            }));
            if (!current(req)) return;
            if (res.status === 429) { quoteFailed(S.tooMany); return; }
            var data = await Failure.net(res.json());
            if (!current(req)) return;

            if (!data.success) {
                if (data.code === 'Unavailable') { handleUnavailable(data.error); return; }
                if (data.code === 'ExtraServiceUnavailable') { await refreshExtrasAfterChange(data.error); return; }
                if (data.code === 'RatePlanUnavailable') { handlePlanGone(); return; }
                quoteFailed(data.error || S.priceFailed);
                return;
            }

            checkExtraPrices(data);
            syncExtraAmounts(data);
            state.quote = data;
            state.quoteState = 'ok';
            els.expectedTotal.value = String(data.total);
            renderSummary();
            if (state.step === 4) renderReview();
            renderProgress();
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (current(req)) quoteFailed(failText(err, S.networkError, 'quote'));
        }
    }

    function quoteFailed(message) {
        state.quoteState = 'error';
        state.quoteError = message;
        renderSummary();
        renderProgress();
    }

    // Kartta gösterilen hizmet fiyatı ile sunucunun hesapladığı birim fiyat farklıysa (fiyat form
    // açıkken değişti) misafire söylenir ve liste güncellenir; toplam zaten sunucudan gelir.
    function checkExtraPrices(data) {
        var changed = [];
        (data.rooms || []).forEach(function (r) {
            (r.extraServices || []).forEach(function (es) {
                var list = state.roomExtras[r.roomId] || [];
                var s = list.find(function (x) { return x.id === es.id; });
                if (s && Number(s.price) !== Number(es.unitPrice)) {
                    s.price = es.unitPrice;
                    changed.push(es.name);
                }
            });
        });
        if (changed.length) {
            if (state.step === 2) renderExtras();
            showAlert(fmt(S.extraPriceChanged, changed.join(', ')), { focus: false });
        }
    }

    // Seçili bir hizmet pasifleşti ya da odadan kaldırıldı: güncel liste alınır, artık sunulmayan
    // seçimler düşer, misafire bildirilir ve fiyat yeniden istenir.
    async function refreshExtrasAfterChange(message) {
        var sel = state.selection;
        var req = begin('select');
        try {
            var lists = await Promise.all(sel.rooms.map(function (r) {
                var q = '?roomId=' + r.id + '&checkIn=' + encodeURIComponent(els.checkIn.value) +
                    '&checkOut=' + encodeURIComponent(els.checkOut.value) + '&guestCount=' + r.guestCount +
                    '&lang=' + encodeURIComponent(lang);
                return Failure.net(fetch(urls.availability + q, { signal: req.signal })).then(function (res) { return Failure.net(res.json()); });
            }));
            if (!current(req)) return;
            var gone = lists.find(function (d) { return !d.available; });
            if (gone) { handleUnavailable(gone.message); return; }
            lists.forEach(function (d, i) { state.roomExtras[sel.rooms[i].id] = d.extraServices || []; });
            Object.keys(state.selectedExtras).forEach(function (k) {
                var x = state.selectedExtras[k];
                var still = (state.roomExtras[x.roomId] || []).some(function (s) { return s.id === x.id; });
                if (!still) delete state.selectedExtras[k];
            });
            writeExtraInputs();
            resetRequestId();
            renderExtras();
            showAlert(fmt(S.extraGone, message || ''), { focus: state.step === 2 });
            if (!extrasStepVisible()) { if (state.step === 2) goToStep(3); }
            else if (state.step > 2) goToStep(2);
            requestQuote();
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (current(req)) quoteFailed(failText(err, S.networkError, 'extras'));
        }
    }

    // ===== ÖZET =====
    function roomDisplayName(id) {
        if (!state.selection) return '';
        var r = state.selection.rooms.find(function (x) { return x.id === id; });
        return r ? r.name : '';
    }

    function summaryRows() {
        var html = '';
        var ci = parseDate(els.checkIn.value), co = parseDate(els.checkOut.value);
        if (ci && co && co > ci) {
            html += '<div class="rw-sum-row"><span>' + esc(S.datesLabel) + '</span><span>' + esc(fmtDate(ci, { day: 'numeric', month: 'short' })) + ' – ' +
                esc(fmtDate(co)) + '<small>' + esc(plural(dayDiff(ci, co), S.night, S.nights)) + '</small></span></div>';
        }
        html += '<div class="rw-sum-row"><span>' + esc(S.guestsLabel) + '</span><span>' + esc(guestText(state.adults, state.children)) + '</span></div>';

        if (state.selection) {
            var quoteRooms = state.quote ? state.quote.rooms : null;
            html += '<div class="rw-sum-rooms">';
            state.selection.rooms.forEach(function (room) {
                var q = quoteRooms ? quoteRooms.find(function (x) { return x.roomId === room.id; }) : null;
                html += '<div class="rw-sum-room"><div class="rw-sum-row rw-sum-room-head"><span><i class="bi bi-house-door me-1" aria-hidden="true"></i>' + esc(room.name) +
                    '<small>' + esc(guestText(room.guestCount, room.childCount)) + '</small></span><span>' + (q ? money(q.roomPrice) : '') + '</span></div>';
                if (q) {
                    // Odanın fiyat planı (Standart'ta satır yok).
                    if (q.ratePlan) {
                        html += '<div class="rw-sum-row rw-sum-extra" data-rate-plan="' + room.id + '"><span>' + esc(S.planLabel) + '</span><span>' + esc(q.ratePlan.name) +
                            (q.ratePlan.nonRefundable ? '<small>' + esc(S.planNonRefundable) + '</small>' : '') + '</span></div>';
                    }
                    // Pansiyon: kayda yazılacak tip (Standart'ta da gösterilir).
                    if (q.boardName) {
                        html += '<div class="rw-sum-row rw-sum-extra" data-board-row="' + room.id + '"><span>' + esc(S.boardLabel) + '</span><span>' + esc(q.boardName) + '</span></div>';
                    }
                    // 03.10.2026 (3.2/K4): çocuk ücreti sunucudan (ChildPolicy), oda toplamının parçası.
                    if (q.childFee > 0 && cfg.childAges) {
                        html += '<div class="rw-sum-row rw-sum-extra" data-child-fee><span><i class="bi bi-person me-1" aria-hidden="true"></i>' +
                            esc(cfg.childAges.childFee) + '</span><span>' + money(q.childFee) + '</span></div>';
                    }
                    (q.extraServices || []).forEach(function (es) {
                        // Ad, odanın hizmet listesindeki (dile çevrilmiş) addan; tutar sunucu teklifinden.
                        var listed = (state.roomExtras[room.id] || []).find(function (s) { return s.id === es.id; });
                        html += '<div class="rw-sum-row rw-sum-extra" data-extra-row="' + room.id + ':' + es.id + '"><span><i class="bi bi-plus-lg me-1" aria-hidden="true"></i>' +
                            esc(listed ? listed.name : es.name) + '</span><span>' + money(es.total) + '</span></div>';
                    });
                }
                html += '</div>';
            });
            html += '</div>';
        }
        // 03.10.2026 (3.3/K6): vergi dökümü — etiketler sunucudan (misafirin dilinde); ayar kapalıysa tax yok.
        if (state.quoteState === 'ok' && state.quote && state.quote.tax) {
            html += '<div class="rw-sum-tax" data-tax-breakdown><div class="rw-sum-row rw-sum-tax-title"><span>' + esc(state.quote.tax.title) + '</span></div>';
            state.quote.tax.lines.forEach(function (l) {
                html += '<div class="rw-sum-row rw-sum-extra"><span>' + esc(l.label) + '</span><span>' + money(l.amount) + '</span></div>';
            });
            html += '</div>';
        }
        return html;
    }

    function renderSummary() {
        els.summaryBody.innerHTML = summaryRows();
        var totalHtml, totalText;
        if (state.quoteState === 'ok' && state.quote) {
            totalHtml = money(state.quote.total);
            totalText = totalHtml;
            els.summaryTotal.dataset.total = String(state.quote.total);
        } else if (state.quoteState === 'pending') {
            totalHtml = '<span class="spinner-border spinner-border-sm me-1" aria-hidden="true"></span>' + esc(S.priceUpdating);
            totalText = S.priceUpdating;
            els.summaryTotal.dataset.total = '';
        } else if (state.quoteState === 'error') {
            totalHtml = esc(S.priceFailed) + ' <button type="button" class="rw-link-btn" data-retry-quote>' + esc(S.retry) + '</button>';
            totalText = S.priceFailed;
            els.summaryTotal.dataset.total = '';
        } else {
            totalHtml = esc(occupancyMessage() || S.priceOnSelect);
            totalText = S.priceOnSelect;
            els.summaryTotal.dataset.total = '';
        }
        els.summaryTotal.innerHTML = totalHtml;
        els.mobileTotal.textContent = totalText;
        if (els.mobileRoom) {
            var roomLabel = Text.mobileRoomLabel(state.selection && state.selection.rooms, S);
            els.mobileRoom.textContent = roomLabel;
            els.mobileRoom.hidden = !roomLabel;
        }
        document.querySelectorAll('[data-retry-quote]').forEach(function (b) {
            b.addEventListener('click', function () { if (state.verified) requestQuote(); else if (state.selection) applySelection(); });
        });
        renderPolicy();
        syncRoomCards();
        syncPayOptions();
    }

    function renderPolicy() {
        var p = state.policy || (state.search && state.search.cancellationPolicy);
        // 06.10.2026 (Faz 6.8c): plan seçiliyse koşul fiyat dökümünden (o planın koşulu; iade edilmezde sezon koşulu geçmez).
        if (state.quoteState === 'ok' && state.quote && state.quote.policyText) p = { text: state.quote.policyText };
        function paragraphs(text) {
            return String(text).split('\n').filter(function (l) { return l.trim(); }).map(function (l) { return '<p>' + esc(l) + '</p>'; }).join('');
        }
        // Odaların planları farklı koşul getiriyorsa her oda kendi koşuluyla yazılır.
        var quoted = state.quoteState === 'ok' && state.quote ? state.quote.rooms || [] : [];
        var perRoom = quoted.length > 1 && quoted.some(function (q) { return q.policyText !== quoted[0].policyText; });
        if (perRoom) {
            els.policy.innerHTML = quoted.map(function (q) {
                return '<p><strong>' + esc(roomDisplayName(q.roomId)) + '</strong></p>' + paragraphs(q.policyText || '');
            }).join('');
            els.policy.hidden = false;
            return;
        }
        if (!p || !p.text) { els.policy.hidden = true; els.policy.innerHTML = ''; return; }
        els.policy.innerHTML = paragraphs(p.text);
        els.policy.hidden = false;
    }

    function renderReview() {
        var guest = [];
        var name = $('GuestName').value.trim(), phone = $('GuestPhone').value.trim(), email = $('GuestEmail').value.trim();
        if (name) guest.push(esc(name));
        if (phone) guest.push('<span dir="ltr">' + esc(phone) + '</span>');
        if (email) guest.push('<span dir="ltr">' + esc(email) + '</span>');
        els.review.innerHTML = summaryRows() +
            (guest.length ? '<div class="rw-sum-row rw-review-guest-row"><span>' + esc(S.guestsLabel) + '</span><span>' + guest.join('<br />') + '</span></div>' : '') +
            '<div class="rw-sum-row rw-sum-total-row"><span>' + esc(S.total) + '</span><strong id="rwReviewTotal">' +
            (state.quoteState === 'ok' && state.quote ? money(state.quote.total) : esc(S.priceUpdating)) + '</strong></div>';
    }

    // ===== 4) MİSAFİR BİLGİLERİ =====
    function validateName(v) { return v && v.trim() ? '' : S.nameRequired; }
    function validatePhone(v) {
        if (!v || !v.trim()) return S.phoneRequired;
        // GuestPhoneRule.IsValid (sunucu) ile aynı kural.
        if (!/^\s*\+?[0-9\s\-\(\)]+$/.test(v)) return S.phoneInvalid;
        var t = v.trim(), digits = t.replace(/\D/g, '');
        var international = t.charAt(0) === '+' || digits.indexOf('00') === 0;
        if (digits.indexOf('00') === 0) digits = digits.slice(2);
        if (lang !== 'tr' || (international && digits.indexOf('90') !== 0))
            return digits.length >= 8 && digits.length <= 15 ? '' : S.phoneInvalid;
        if (digits.length === 12 && digits.indexOf('90') === 0) digits = digits.slice(2);
        if (digits.length === 11 && digits.charAt(0) === '0') digits = digits.slice(1);
        var first = digits.charAt(0);
        var ok = digits.length === 10 && ((first >= '2' && first <= '5') || digits.indexOf('850') === 0);
        return ok ? '' : S.phoneInvalid;
    }
    function validateEmail(v) {
        if (!v || !v.trim()) return '';
        return /^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(v.trim()) ? '' : S.emailInvalid;
    }

    // 06.10.2026: kimlik no — T.C. kimlik no (11 hane + kontrol haneleri) ya da pasaport (harf/rakam 5–30). Sunucu da denetler.
    function identityType() {
        var r = form.querySelector('input[name="IdentityType"]:checked');
        return r ? r.value : 'Passport';
    }
    function isValidTc(s) {
        if (!/^[1-9][0-9]{10}$/.test(s)) return false;
        var d = s.split('').map(Number);
        var d10 = ((d[0] + d[2] + d[4] + d[6] + d[8]) * 7 - (d[1] + d[3] + d[5] + d[7])) % 10;
        if (d10 < 0) d10 += 10;
        var sum10 = d.slice(0, 10).reduce(function (a, b) { return a + b; }, 0);
        return d10 === d[9] && sum10 % 10 === d[10];
    }
    function validateIdentity(v) {
        v = (v || '').trim();
        if (!v) return cfg.identityRequired ? S.identityRequired : '';
        if (identityType() === 'TurkishIdentity') return isValidTc(v.replace(/\s/g, '')) ? '' : S.tcInvalid;
        var p = v.replace(/[\s-]/g, '');
        return /^[A-Za-z0-9]{5,30}$/.test(p) ? '' : S.passportInvalid;
    }

    function setFieldError(id, msg) {
        var input = $(id), err = $('err-' + id);
        if (err) err.textContent = msg || '';
        if (input) {
            input.classList.toggle('is-invalid', !!msg);
            if (msg) input.setAttribute('aria-invalid', 'true'); else input.removeAttribute('aria-invalid');
        }
    }

    function guestValid(show) {
        var errs = {
            GuestName: validateName($('GuestName').value),
            GuestPhone: validatePhone($('GuestPhone').value),
            GuestEmail: validateEmail($('GuestEmail').value),
            PassportNumber: validateIdentity($('PassportNumber').value)
        };
        if (show) Object.keys(errs).forEach(function (k) { setFieldError(k, errs[k]); });
        return !errs.GuestName && !errs.GuestPhone && !errs.GuestEmail && !errs.PassportNumber;
    }

    (function () {
        var input = $('PassportNumber');
        function revalidate(force) {
            if (force || input.classList.contains('is-invalid')) setFieldError('PassportNumber', validateIdentity(input.value));
            renderProgress();
        }
        form.querySelectorAll('input[name="IdentityType"]').forEach(function (r) {
            r.addEventListener('change', function () {
                var tc = identityType() === 'TurkishIdentity';
                input.placeholder = tc ? S.tcPlaceholder : S.passportPlaceholder;
                input.setAttribute('inputmode', tc ? 'numeric' : 'text');
                revalidate(!!input.value.trim());
            });
        });
        input.addEventListener('blur', function () { revalidate(true); });
        input.addEventListener('input', function () { revalidate(false); });
    })();

    function focusFirstError() {
        var el = document.querySelector('.rw-panel:not([hidden]) [aria-invalid="true"]');
        if (el) { el.focus(); el.scrollIntoView({ block: 'center', behavior: prefersReducedMotion() ? 'auto' : 'smooth' }); }
    }

    ['GuestName', 'GuestPhone', 'GuestEmail'].forEach(function (id) {
        var el = $(id);
        el.addEventListener('blur', function () {
            var v = el.value;
            setFieldError(id, id === 'GuestName' ? validateName(v) : id === 'GuestPhone' ? validatePhone(v) : validateEmail(v));
            renderProgress();
        });
        el.addEventListener('input', function () {
            if (el.classList.contains('is-invalid')) {
                var v = el.value;
                setFieldError(id, id === 'GuestName' ? validateName(v) : id === 'GuestPhone' ? validatePhone(v) : validateEmail(v));
            }
            renderProgress();
        });
    });

    // ===== 5) ÖDEME VE ONAY =====
    function selectedPayment() {
        var r = form.querySelector('input[name="PaymentMethod"]:checked');
        return r ? r.value : '';
    }
    function updateSubmitLabel() {
        var card = selectedPayment() === 'CreditCard';
        var label = els.submit.querySelector('.rw-btn-label');
        if (!state.submitting) label.textContent = card ? S.submitCard : S.submitRequest;
        updateActionBars();
    }
    form.querySelectorAll('input[name="PaymentMethod"]').forEach(function (r) {
        r.addEventListener('change', function () {
            document.querySelectorAll('[data-pay-info]').forEach(function (box) { box.hidden = box.dataset.payInfo !== r.value; });
            setFieldError('PaymentMethod', '');
            updateSubmitLabel();
        });
    });
    els.terms.addEventListener('change', function () {
        if (!els.terms.checked) return;
        setFieldError('AcceptTerms', '');
        $('rwTerms').classList.remove('rw-attention');
    });

    // Koşul onayı eksik (01.10.2026): yalnız focus() kutuyu ekranın altına getiriyordu; mobilde sabit alt
    // çubuk kutuyu ve hata yazısını örtüyor, misafir neden gönderilmediğini anlamıyordu. Kart ortalanır ve vurgulanır.
    function focusTerms(message) {
        setFieldError('AcceptTerms', message);
        closeMobileSummary();
        var card = $('rwTerms');
        card.classList.remove('rw-attention');
        void card.offsetWidth; // animasyon her denemede yeniden oynasın
        card.classList.add('rw-attention');
        card.scrollIntoView({ block: 'center', behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
        els.terms.focus({ preventScroll: true });
    }
    els.priceConfirmCheck.addEventListener('change', function () { state.priceConfirmPending = !els.priceConfirmCheck.checked; });

    function showPriceConfirm(message) {
        state.priceConfirmPending = true;
        els.priceConfirmText.textContent = message || S.priceChanged;
        els.priceConfirmCheck.checked = false;
        els.priceConfirm.hidden = false;
        els.priceConfirm.scrollIntoView({ block: 'center', behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
        els.priceConfirmCheck.focus({ preventScroll: true });
    }

    // Enter ile örtük gönderim yalnız son adımda kayıt yapar; önceki adımlarda o adımın ana eylemidir.
    form.addEventListener('submit', function (e) {
        e.preventDefault();
        if (state.step === 4) { submit(); return; }
        runPanelPrimary();
    });

    async function submit() {
        if (state.submitting) return; // çift tıklama: ikinci gönderim yok (sunucu da aynı kimliği tanır)
        hideAlert();

        if (!stepAllowed(3)) { goToStep(Math.min(state.maxStep, 1)); return; }
        if (!guestValid(true)) { goToStep(3); focusFirstError(); return; }
        if (!selectedPayment()) {
            setFieldError('PaymentMethod', S.paymentRequired);
            var first = form.querySelector('input[name="PaymentMethod"]');
            if (first) first.focus();
            return;
        }
        if (!els.terms.checked) {
            focusTerms(S.termsRequired);
            return;
        }
        els.terms.removeAttribute('aria-invalid');
        if (state.quoteState !== 'ok') return;
        if (state.priceConfirmPending) { els.priceConfirmCheck.focus(); return; }

        writeExtraInputs();
        if (!els.clientRequestId.value) resetRequestId();

        var label = els.submit.querySelector('.rw-btn-label');
        var idle = label.textContent;
        var succeeded = false;
        state.submitting = true;
        els.submit.disabled = true;
        els.submit.setAttribute('aria-busy', 'true');
        label.innerHTML = '<span class="spinner-border spinner-border-sm me-2" aria-hidden="true"></span>' + esc(S.submitting);
        updateActionBars();

        try {
            var res = await Failure.net(fetch(urls.submit, {
                method: 'POST',
                headers: { 'RequestVerificationToken': token() },
                body: new FormData(form)
            }));
            if (res.status === 429) { showAlert(S.tooMany, { retry: submit, retryLabel: S.retrySubmit }); return; }
            var data;
            try { data = await res.json(); }
            catch (_) {
                // Gövde JSON değil: kayıt oluşmuş olabilir; aynı gönderim kimliğiyle tekrar denemek güvenli.
                showAlert(S.networkError, { retry: submit, retryLabel: S.retrySubmit });
                return;
            }

            if (data.success) {
                succeeded = true;
                window.location.href = data.redirectUrl;
                return;
            }

            var errors = data.errors || {};
            if (data.code === 'PriceChanged') {
                // Yeni fiyat sunucudan alınır; misafir görüp onaylamadan gönderilemez.
                await requestQuote();
                if (state.step !== 4) goToStep(4);
                renderReview();
                showPriceConfirm(errors[''] || S.priceChanged);
                return;
            }
            if (data.code === 'TermsChanged') { await handleTermsChanged(errors['AcceptTerms']); return; }
            if (data.code === 'Unavailable') { handleUnavailable(errors['']); return; }
            if (data.code === 'ExtraServiceUnavailable') { await refreshExtrasAfterChange(errors['']); return; }
            if (data.code === 'RatePlanUnavailable') { handlePlanGone(); return; }

            var target = null;
            Object.keys(errors).forEach(function (k) {
                if (k === '') return;
                setFieldError(k, errors[k]);
                if (['GuestName', 'GuestPhone', 'GuestEmail', 'PassportNumber', 'Notes'].indexOf(k) >= 0) target = target === null ? 3 : Math.min(target, 3);
                else if (k === 'RoomId') target = 1;
                else if (k === 'CheckInDate' || k === 'CheckOutDate' || k === 'GuestCount' || k === 'ChildCount') target = 0;
            });
            if (errors['']) showAlert(errors[''], { focus: target === null });
            if (target !== null && target !== state.step) {
                if (target === 0) state.maxStep = 0;
                goToStep(target);
            }
            if (target === null && errors['AcceptTerms']) focusTerms(errors['AcceptTerms']);
            else focusFirstError();
        } catch (err) {
            // Ağ kopması / yanıt kaybı: kayıt oluşmuş olabilir. Gönderim kimliği korunur; tekrar
            // gönderimde sunucu ilk kaydı döndürür, ikinci rezervasyon açılmaz. Çizim/programlama hatası (H7) ağ
            // hatası diye gösterilmez: konsola yazılır, genel metin çıkar; tekrar gönder aynı kimlikle güvenli kalır.
            showAlert(failText(err, S.networkError, 'submit'), { retry: submit, retryLabel: S.retrySubmit });
        } finally {
            if (!succeeded) {
                state.submitting = false;
                els.submit.disabled = false;
                els.submit.removeAttribute('aria-busy');
                label.textContent = idle;
                updateSubmitLabel();
            }
        }
    }

    // ===== YASAL METİNLER =====
    function legalDocFromTemplate(id) {
        var t = els.legalTemplates.querySelector('template[data-legal-id="' + id + '"]');
        if (!t) return null;
        return { id: id, title: t.dataset.legalTitle, url: t.dataset.legalUrl, html: t.innerHTML };
    }

    function openLegal(id, opener) {
        var doc = legalDocFromTemplate(id);
        if (!doc || !doc.html || !doc.html.trim()) return; // boş metin için "okundu" izlenimi verilmez
        els.legalDialogTitle.textContent = doc.title;
        els.legalDialogBody.innerHTML = doc.html;
        els.legalDialogLink.href = doc.url;
        openDialog(els.legalDialog, opener);
    }

    document.querySelectorAll('[data-legal]').forEach(function (b) {
        b.addEventListener('click', function () { openLegal(b.dataset.legal, b); });
    });

    // Koşullar form açıkken değişti: güncel metin ve sürümü alınır, pencere yeni metinle açılır;
    // onay kutusu temizlenir — misafir yeni metni görmeden onay kaydedilmez.
    async function handleTermsChanged(message) {
        els.terms.checked = false;
        try {
            var res = await fetch(urls.legal, { headers: { 'Accept': 'application/json' } });
            var data = await res.json();
            var holder = els.legalTemplates;
            holder.innerHTML = '';
            (data.documents || []).forEach(function (d) {
                var t = document.createElement('template');
                t.dataset.legalId = d.id;
                t.dataset.legalTitle = d.title;
                t.dataset.legalUrl = d.url;
                t.innerHTML = (d.onlyTurkishNote ? '<p class="rw-legal-note">' + esc(d.onlyTurkishNote) + '</p>' : '') + d.html;
                holder.appendChild(t);
            });
            var links = $('rwLegalLinks');
            links.innerHTML = (data.documents || []).map(function (d) {
                return '<li><button type="button" class="rw-link-btn" data-legal="' + esc(d.id) + '">' + esc(d.title) + '</button></li>';
            }).join('');
            links.querySelectorAll('[data-legal]').forEach(function (b) {
                b.addEventListener('click', function () { openLegal(b.dataset.legal, b); });
            });
            els.termsVersion.value = data.termsVersion || '';
            focusTerms(message || S.termsChanged);
            if (data.documents && data.documents.length) openLegal(data.documents[0].id, els.terms);
        } catch (_) {
            focusTerms(message || S.termsChanged);
        }
    }

    // ===== PENCERELER (dialog) =====
    // Yerel <dialog> modal: arka plan etkisiz, Esc kapatır. Kapanınca odak açan düğmeye döner. Tab pencerenin içinde döner
    // (son öğeden ilkine), tarayıcı çubuğuna ya da arkadaki sayfaya kaçmaz.
    function openDialog(dlg, opener) {
        dlg._opener = opener || document.activeElement;
        dlg._returnCard = null;
        if (typeof dlg.showModal === 'function') dlg.showModal(); else dlg.setAttribute('open', '');
        var closeBtn = dlg.querySelector('[data-close-dialog]');
        if (closeBtn) closeBtn.focus();
    }
    function closeDialog(dlg) {
        if (typeof dlg.close === 'function') dlg.close(); else dlg.removeAttribute('open');
    }
    function focusables(root) {
        return Array.prototype.filter.call(root.querySelectorAll(
            'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'),
            function (el) { return !el.hidden && !el.closest('[hidden]') && el.getClientRects().length > 0; });
    }
    [els.roomDialog, els.legalDialog].forEach(function (dlg) {
        dlg.addEventListener('close', function () {
            if (dlg === els.roomDialog) { stayQuoteSeq++; cancel('roomInfo'); roomDialogState = null; }
            if (dlg._opener && document.contains(dlg._opener)) {
                dlg._opener.focus({ preventScroll: !!dlg._returnCard });
                // Seçimden sonra misafir aynı kartın başına döner; kart görünüyorsa sayfa kaymaz.
                if (dlg._returnCard && document.contains(dlg._returnCard)) dlg._returnCard.scrollIntoView({ block: 'nearest' });
            }
        });
        dlg.addEventListener('click', function (e) { if (e.target === dlg) closeDialog(dlg); });
        dlg.addEventListener('keydown', function (e) {
            if (e.key !== 'Tab') return;
            var list = focusables(dlg);
            if (!list.length) { e.preventDefault(); return; }
            var first = list[0], last = list[list.length - 1];
            if (e.shiftKey && (document.activeElement === first || !dlg.contains(document.activeElement))) { e.preventDefault(); last.focus(); }
            else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
        });
        dlg.querySelectorAll('[data-close-dialog]').forEach(function (b) {
            b.addEventListener('click', function () { closeDialog(dlg); });
        });
    });

    // ===== ODA PENCERESİ ("Oda ayrıntıları") =====
    // Galeri ve oda özeti; altta seçilen tarihler, gece, bu odanın toplamı ve iptal koşulu ile "Bu odayı seç".
    // Seçim listedeki düğmeyle AYNI yoldan geçer (addRoom/removeRoom); tutar ve koşul JS'te hesaplanmaz:
    //   • oda seçiliyse sihirbazın fiyat dökümünden (özetle aynı satır),
    //   • seçili değilse /Room/StayQuote'tan — sihirbazın bu odaya yazacağı kişi, çocuk, yaş ve planla (kayıtla aynı hesap).
    var roomDialogState = null;   // { id, images, gallery }
    var stayQuoteCache = {};
    var dlgFoot = $('rwRoomDialogFoot'), dlgSelect = $('rwRoomDialogSelect'), dlgRemove = $('rwRoomDialogRemove');
    function dlgPart(name) { return dlgFoot ? dlgFoot.querySelector('[data-rd-' + name + ']') : null; }

    function dialogPlan(r) {
        var sel = selectedRoom(r.id);
        return Rooms.dialogPlan({ selected: sel ? planValue(sel) : null, hasPlans: hasPlans(), card: cardPlanChoice(r.id), filter: filterPlanValue() });
    }
    // Kartta işaretli plan: tip kartında "Fiyat seçeneği" listesi, tek oda kartında işaretli plan; plan denetimi yoksa null.
    function cardPlanChoice(id) {
        var card = cardElement(id);
        if (!card) return null;
        var group = card.querySelector('[data-group-plan]');
        if (group) return group.value;
        var radio = card.querySelector('input[data-plan="' + id + '"]:checked');
        return radio ? radio.value : null;
    }
    function planName(value) {
        if (!hasPlans()) return '';
        if (!value) return state.search.standardPlanName || '';
        var p = (state.search.ratePlans || []).find(function (x) { return String(x.id) === String(value); });
        return p ? p.name : '';
    }

    // Özet kutusundaki koşul: renderPolicy ile aynı seçim (plan koşulu, odalara göre koşul ya da oda/grup koşulu).
    function summaryPolicyText(roomId) {
        var quoted = state.quoteState === 'ok' && state.quote ? state.quote.rooms || [] : [];
        var perRoom = quoted.length > 1 && quoted.some(function (q) { return q.policyText !== quoted[0].policyText; });
        if (perRoom) {
            var line = quoted.find(function (q) { return q.roomId === roomId; });
            return line ? line.policyText || '' : '';
        }
        if (state.quoteState === 'ok' && state.quote && state.quote.policyText) return state.quote.policyText;
        var p = state.policy || (state.search && state.search.cancellationPolicy);
        return p && p.text ? p.text : '';
    }

    function setDialogPolicy(text) {
        var shortEl = dlgPart('policy');
        if (shortEl) { shortEl.textContent = Rooms.firstLine(text); shortEl.hidden = !text; }
        var box = els.roomDialogBody.querySelector('[data-rd-policy-full]');
        if (box) {
            box.innerHTML = String(text || '').split('\n').filter(function (l) { return l.trim(); }).map(function (l) { return '<p>' + esc(l) + '</p>'; }).join('');
            box.closest('.rw-rd-policy-box').hidden = !text;
        }
    }
    function setDialogTotal(amount, pending) {
        var total = dlgPart('total');
        if (!total) return;
        if (pending) total.innerHTML = '<span class="spinner-border spinner-border-sm me-1" aria-hidden="true"></span>' + esc(S.priceUpdating);
        else total.textContent = amount === null || amount === undefined ? '' : money(amount);
    }

    // Alt çubuk ve düğme: seçim, kalış kuralı ve oda/kişi sınırı listedeki kurallarla aynı.
    function renderRoomDialogStay() {
        if (!dlgFoot) return;
        var st = roomDialogState;
        var r = st && state.search ? findCard(st.id) : null;
        if (!r) { dlgFoot.hidden = true; return; }
        dlgFoot.hidden = false;
        var sel = selectedRoom(r.id);
        var note = ruleNote(r);
        var plan = dialogPlan(r);
        var planned = !sel && !note ? planAddRoom(r, plan) : null;
        var action = Rooms.dialogAction({ ruleNote: note, selected: !!sel, refusal: planned && planned.refusal ? refusalText(planned.refusal) : '' });

        dlgSelect.hidden = action.mode === 'blocked';
        dlgSelect.disabled = action.disabled;
        dlgSelect.setAttribute('aria-pressed', action.pressed ? 'true' : 'false');
        dlgSelect.dataset.roomId = String(r.id);
        dlgRemove.hidden = !action.removable;
        dlgRemove.dataset.roomId = String(r.id);
        var noteEl = dlgPart('note');
        noteEl.textContent = action.note;
        noteEl.hidden = !action.note;

        var occ = sel || (planned && planned.entry) || null;
        var ci = parseDate(state.search.checkIn), co = parseDate(state.search.checkOut);
        dlgPart('dates').textContent = fmt(S.nightsSummary, state.search.nights, fmtDate(ci), fmtDate(co)) +
            (occ ? ' · ' + guestText(occ.guestCount, occ.childCount) : '');
        var name = planName(plan);
        dlgPart('total-note').textContent = fmt(S.totalFor, state.search.nights) + (name ? ' · ' + name : '');

        if (sel) {
            // Seçili oda: özetteki fiyat dökümü (oda + çocuk bedeli) ve özetteki koşul.
            stayQuoteSeq++;
            setDialogTotal(cardPrice(r), state.quoteState === 'pending');
            setDialogPolicy(state.quoteState === 'pending' ? '' : summaryPolicyText(r.id));
            return;
        }
        if (note || !planned || planned.refusal) {
            // Seçilemeyen oda: kartta görünen (sunucunun) tutar; koşul sorulmaz.
            stayQuoteSeq++;
            setDialogTotal(filteredPrice(r), false);
            setDialogPolicy('');
            return;
        }
        loadStayQuote(r, planned, plan);
    }

    async function loadStayQuote(r, planned, plan) {
        var index = planned.rooms.length - 1;
        var ages = Rooms.childAgesFor(planned.rooms, index, childAges() || []);
        var query = Rooms.stayQuoteQuery({
            roomId: r.id, checkIn: state.search.checkIn, checkOut: state.search.checkOut,
            guests: planned.entry.guestCount, children: planned.entry.childCount, childAges: ages, ratePlanId: plan,
            // Grupta (başka oda seçiliyken) koşul, fiyat dökümündeki gibi grubun toplam yetişkiniyle seçilir.
            policyGuests: planned.rooms.length > 1 ? state.search.guestCount : null
        });
        function apply(data) {
            if (!roomDialogState || roomDialogState.id !== r.id || selectedRoom(r.id)) return;
            if (data && data.success) {
                setDialogTotal(data.total, false);
                setDialogPolicy(data.policyText || '');
            } else {
                setDialogTotal(filteredPrice(r), false);
                setDialogPolicy('');
                var noteEl = dlgPart('note');
                if (data && data.error) { noteEl.textContent = data.error; noteEl.hidden = false; }
            }
        }
        var token = ++stayQuoteSeq;
        setDialogTotal(null, true);
        setDialogPolicy('');
        var data = await fetchStayQuote(query);
        if (token === stayQuoteSeq) apply(data);
    }

    // Aynı sorgu tek kez sorulur (pencere yeniden açılınca ya da oda bilgisi gelince yeniden istek yok; hız sınırı).
    // Başarısız yanıt saklanmaz.
    var stayQuoteSeq = 0;
    function fetchStayQuote(query) {
        if (!stayQuoteCache[query]) {
            stayQuoteCache[query] = fetch(urls.stayQuote + query, { headers: { 'Accept': 'application/json' } })
                .then(function (res) { return res.status === 429 ? { success: false, error: S.tooMany } : res.json(); })
                .then(function (d) { if (!d || !d.success) delete stayQuoteCache[query]; return d || { success: false }; },
                    function () { delete stayQuoteCache[query]; return { success: false }; });
        }
        return stayQuoteCache[query];
    }

    // Seçimden sonra odak kartın seçim düğmesine (planlıysa işaretli plana) döner.
    function cardElement(id) {
        return Array.from(els.singleList.querySelectorAll('[data-room-card]')).find(function (element) {
            return element.roomGroup && element.roomGroup.members.some(function (room) { return room.id === id; });
        }) || null;
    }
    function cardFocusTarget(id) {
        var card = cardElement(id);
        if (!card) return null;
        return { card: card, el: card.querySelector('[data-select-room], [data-group-select]:not([hidden]), [data-group-quantity]') ||
            card.querySelector('input[data-plan]:checked') || card.querySelector('[data-room-info]') };
    }

    if (dlgSelect) dlgSelect.addEventListener('click', function () {
        var st = roomDialogState;
        var r = st ? findCard(st.id) : null;
        if (!r) return;
        if (selectedRoom(r.id)) { removeFromDialog(r); return; }
        var refusal = addRoom(r.id, dialogPlan(r), { quiet: true });
        if (refusal) { renderRoomDialogStay(); return; }
        var target = cardFocusTarget(r.id);
        if (target && target.el) { els.roomDialog._opener = target.el; els.roomDialog._returnCard = target.card; }
        closeDialog(els.roomDialog);
        announce(fmt(S.roomAdded, r.name));
    });
    if (dlgRemove) dlgRemove.addEventListener('click', function () {
        var r = roomDialogState ? findCard(roomDialogState.id) : null;
        if (r && selectedRoom(r.id)) removeFromDialog(r);
    });
    function removeFromDialog(r) {
        removeRoom(r.id);
        renderRoomDialogStay();
        announce(fmt(S.roomRemoved, r.name));
        dlgSelect.focus();
    }

    // ----- Galeri: oda sayfasıyla ortak modül (wwwroot/js/room-gallery.js) -----
    // Önceki/sonraki (sonda başa döner), kaydırma, ok tuşları (pencerenin her yerinde), "1 / 4" (aria-live); büyük görsele
    // tıklayınca tam ekran görüntüleyici (←/→/Esc, odak tuzağı, kapanınca odak geri). Aynı davranış Room/Details'te.
    var Gallery = window.RoomGallery;
    function galleryStrings() {
        return { label: S.galleryLabel, prev: S.galleryPrev, next: S.galleryNext, photoPosition: S.photoPosition,
            open: S.galleryOpen, close: S.galleryClose, viewer: S.galleryViewer };
    }
    function galleryHtml(images, name) {
        if (!images.length || !Gallery) return '<div class="rw-room-noimg rw-rd-noimg" aria-hidden="true"><i class="bi bi-house-door"></i></div>';
        return Gallery.markup(images, galleryStrings(), { name: name, width: 960, height: 640 });
    }
    function bindGallery(name) {
        var root = els.roomDialogBody.querySelector('[data-rg]');
        if (!root || !Gallery || !roomDialogState) return;
        roomDialogState.gallery = Gallery.mount(root, roomDialogState.images, { strings: galleryStrings(), keyScope: els.roomDialog, name: name });
    }

    function roomFactsHtml(info, card) {
        // Önce karar verdiren bilgiler: kişi, yatak, manzara, pansiyon/kahvaltı; olmayan alan atlanır.
        var facts = ['<li><i class="bi bi-people" aria-hidden="true"></i>' + esc(fmt(S.maxGuests, info.capacity)) + '</li>'];
        if (info.bedLayout) facts.push('<li><i class="bi bi-moon" aria-hidden="true"></i>' + esc(S.bed) + ': ' + esc(info.bedLayout) + '</li>');
        if (info.viewDescription) facts.push('<li><i class="bi bi-image" aria-hidden="true"></i>' + esc(S.view) + ': ' + esc(info.viewDescription) + '</li>');
        var board = '';
        if (card && state.search && state.search.boardNames) {
            var value = dialogPlan(card);
            var p = value ? (state.search.ratePlans || []).find(function (x) { return String(x.id) === value; }) : null;
            var code = (p && p.board) || card.standardBoard;
            board = code ? state.search.boardNames[code] || '' : '';
            if (board) facts.push('<li data-rd-board="' + esc(code) + '"><i class="bi ' + boardIcon(code) + '" aria-hidden="true"></i>' + esc(S.boardLabel) + ': ' + esc(board) + '</li>');
            // Planın "fiyata dahil" notu (karttaki seçenekle aynı metin).
            if (p && p.note) facts.push('<li data-rd-plan-note><i class="bi bi-info-circle" aria-hidden="true"></i>' + esc(p.note) + '</li>');
        }
        if (!board && info.includesBreakfast) facts.push('<li><i class="bi bi-cup-hot" aria-hidden="true"></i>' + esc(S.breakfastIncluded) + '</li>');
        if (info.areaSqm) facts.push('<li><i class="bi bi-arrows-angle-expand" aria-hidden="true"></i>' + esc(fmt(S.sqm, info.areaSqm)) + '</li>');
        return '<ul class="rw-room-facts rw-room-facts-lg rw-rd-facts">' + facts.join('') + '</ul>';
    }

    function roomInfoHtml(info, card) {
        var html = '<div class="rw-rd-grid"><div class="rw-rd-media">' + galleryHtml(info.images || [], info.name) + '</div>' +
            '<div class="rw-rd-summary">' +
            (card && card.typeName ? '<p class="rw-room-type">' + esc(card.typeName) + '</p>' : '') +
            roomFactsHtml(info, card);
        if (info.includesTaxes) html += '<div class="rw-tags"><span class="rw-tag"><i class="bi bi-receipt" aria-hidden="true"></i>' + esc(S.taxesIncluded) + '</span></div>';
        if (card && state.search && (card.capacity < state.search.guestCount || card.maxChildren < state.search.childCount))
            html += '<p class="rw-partial-note">' + esc(fmt(S.partialRoomNote, card.capacity)) + '</p>';
        html += '<section class="rw-rd-policy-box" hidden><h3 class="rw-rd-subtitle">' + esc(S.cancellationTitle) + '</h3><div data-rd-policy-full></div></section>' +
            '</div></div>';
        // Sonra açıklama ve diğer olanaklar, ev kuralları.
        var more = '';
        if (info.description) more += '<div class="rw-room-desc">' + String(info.description).split('\n').filter(function (l) { return l.trim(); }).map(function (l) { return '<p>' + esc(l) + '</p>'; }).join('') + '</div>';
        var list = (info.features || []).map(function (f) { return '<li><i class="' + esc(f.icon) + '" aria-hidden="true"></i>' + (f.quantity > 1 ? f.quantity + ' × ' : '') + esc(f.name) + '</li>'; })
            .concat((info.amenities || []).map(function (a) { return '<li><i class="' + esc(a.icon) + '" aria-hidden="true"></i>' + esc(a.name) + '</li>'; }));
        if (list.length) more += '<ul class="rw-amenities rw-amenities-lg">' + list.join('') + '</ul>';
        var rules = [];
        if (info.checkInTime || info.checkOutTime) rules.push('<li><i class="bi bi-box-arrow-in-right" aria-hidden="true"></i>' + esc(fmt(S.checkInTime, info.checkInTime)) + ' · ' + esc(fmt(S.checkOutTime, info.checkOutTime)) + '</li>');
        if (info.petsAllowed === true) rules.push('<li><i class="bi bi-heart" aria-hidden="true"></i>' + esc(S.pets) + '</li>');
        if (info.petsAllowed === false) rules.push('<li><i class="bi bi-slash-circle" aria-hidden="true"></i>' + esc(S.noPets) + '</li>');
        if (info.smokingAllowed === true) rules.push('<li><i class="bi bi-wind" aria-hidden="true"></i>' + esc(S.smoking) + '</li>');
        if (info.smokingAllowed === false) rules.push('<li><i class="bi bi-slash-circle" aria-hidden="true"></i>' + esc(S.noSmoking) + '</li>');
        if (rules.length) more += '<ul class="rw-room-facts rw-room-facts-lg rw-rd-rules">' + rules.join('') + '</ul>';
        return html + (more ? '<div class="rw-rd-more">' + more + '</div>' : '');
    }

    async function openRoomInfo(id, opener) {
        var card = findCard(id);
        roomDialogState = { id: id, images: [], gallery: null };
        els.roomDialogTitle.textContent = card ? card.name : S.loading;
        els.roomDialogBody.innerHTML = '<div class="rw-status"><span class="spinner-border spinner-border-sm me-2" aria-hidden="true"></span>' + esc(S.loading) + '</div>';
        if (dlgFoot) { dlgFoot.hidden = true; dlgPart('note').hidden = true; }
        openDialog(els.roomDialog, opener);
        renderRoomDialogStay();
        var req = begin('roomInfo');
        try {
            var res = await Failure.net(fetch(urls.roomInfo + '?id=' + id, { signal: req.signal }));
            if (!current(req)) return;
            if (!res.ok) throw Failure.http('http');
            var r = await Failure.net(res.json());
            if (!current(req) || !roomDialogState || roomDialogState.id !== id) return;
            els.roomDialogTitle.textContent = r.name;
            roomDialogState.images = r.images || [];
            els.roomDialogBody.innerHTML = roomInfoHtml(r, findCard(id));
            els.roomDialogBody.scrollTop = 0;
            bindGallery(r.name);
            renderRoomDialogStay();
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (!current(req)) return;
            if (!card) els.roomDialogTitle.textContent = S.details;
            els.roomDialogBody.innerHTML = '<p>' + esc(failText(err, S.networkError, 'roomInfo')) + '</p>';
            renderRoomDialogStay();
        }
    }

    // ===== MÜSAİTLİK TAKVİMİ (oda × gün) =====
    // Bir gecenin boş olması, aynı odanın bütün konaklama boyunca boş olduğu anlamına gelmez: seçilen
    // aralık her oda satırında ayrıca değerlendirilir ve kesin karar aramada sunucuda verilir.
    var calendarOpen = false;
    var calFrom = null;
    var calData = null;
    var calPick = null; // { date, roomId }: bu oda satırında son gece bekleniyor
    var CAL_DAYS = 14;
    var calCache = {};

    function openCalendar() {
        if (calendarOpen) return;
        calendarOpen = true;
        els.calToggle.setAttribute('aria-expanded', 'true');
        els.calendar.hidden = false;
        var ci = parseDate(els.checkIn.value), today = parseDate(cfg.today);
        calFrom = ci && ci >= today ? ci : today;
        loadCalendar();
    }
    els.calToggle.addEventListener('click', function () {
        if (calendarOpen) {
            calendarOpen = false;
            els.calToggle.setAttribute('aria-expanded', 'false');
            els.calendar.hidden = true;
        } else {
            openCalendar();
        }
    });
    els.calPrev.addEventListener('click', function () {
        var today = parseDate(cfg.today);
        var prev = addDays(calFrom, -CAL_DAYS);
        calFrom = prev < today ? today : prev;
        loadCalendar();
    });
    els.calNext.addEventListener('click', function () {
        var max = parseDate(cfg.maxDate);
        var next = addDays(calFrom, CAL_DAYS);
        if (next <= max) { calFrom = next; loadCalendar(); }
    });

    async function loadCalendar() {
        var key = iso(calFrom) + '|' + state.adults;
        els.calRange.textContent = fmtDate(calFrom, { day: 'numeric', month: 'short' }) + ' – ' + fmtDate(addDays(calFrom, CAL_DAYS - 1));
        els.calPrev.disabled = calFrom <= parseDate(cfg.today);
        if (calCache[key]) { calData = calCache[key]; renderCalendar(); return; }
        var req = begin('grid');
        els.calGrid.setAttribute('aria-busy', 'true');
        els.calGrid.innerHTML = '<div class="rw-status"><span class="spinner-border spinner-border-sm me-2" aria-hidden="true"></span>' + esc(S.loading) + '</div>';
        try {
            var res = await Failure.net(fetch(urls.grid + '?from=' + iso(calFrom) + '&days=' + CAL_DAYS + '&guests=' + state.adults, { signal: req.signal }));
            if (!current(req)) return;
            if (res.status === 429) throw { tooMany: true };
            var data = await Failure.net(res.json());
            if (!current(req)) return;
            if (data.error) throw Failure.http('grid');
            calCache[key] = data;
            calData = data;
            renderCalendar();
        } catch (err) {
            if (err && err.name === 'AbortError') return;
            if (!current(req)) return;
            // Takvim yanıtı alınamadı → "Takvim yüklenemedi"; çizim hatası (H7) → konsol + genel metin.
            els.calGrid.innerHTML = '<div class="rw-empty"><p>' + esc(failText(err, S.gridError, 'calendar')) + '</p>' +
                '<button type="button" class="btn rw-btn-ghost" id="rwCalRetry">' + esc(S.retry) + '</button></div>';
            $('rwCalRetry').addEventListener('click', loadCalendar);
        } finally {
            if (current(req)) els.calGrid.removeAttribute('aria-busy');
        }
    }

    function renderCalendar() {
        if (!calendarOpen) return;
        var key = iso(calFrom) + '|' + state.adults;
        if (!calData || calData.from + '|' + state.adults !== key) {
            if (calCache[key]) calData = calCache[key]; else { loadCalendar(); return; }
        }
        var ci = parseDate(els.checkIn.value), co = parseDate(els.checkOut.value);
        var hasRange = ci && co && co > ci;
        var dates = [];
        for (var i = 0; i < calData.days; i++) dates.push(addDays(parseDate(calData.from), i));
        els.calPriceNote.textContent = fmt(S.gridPriceFor, state.adults);

        var head = '<th scope="col" class="rw-cal-roomcol">' + esc(S.roomsLabel) + '</th>' + dates.map(function (d) {
            var inRange = hasRange && d >= ci && d < co;
            return '<th scope="col" class="' + (inRange ? 'is-range' : '') + '"><span class="rw-cal-dow">' + esc(fmtDate(d, { weekday: 'short' })) + '</span>' +
                '<span class="rw-cal-day">' + esc(fmtDate(d, { day: 'numeric' })) + '</span><span class="rw-cal-mon">' + esc(fmtDate(d, { month: 'short' })) + '</span></th>';
        }).join('');

        var body = calData.rooms.map(function (room) {
            var rangeNote = '';
            if (hasRange) {
                var nightsIn = room.nights.filter(function (n) { var d = parseDate(n.date); return d >= ci && d < co; });
                if (nightsIn.length) {
                    var ok = nightsIn.every(function (n) { return n.status === 'available'; });
                    rangeNote = '<span class="rw-cal-rangenote ' + (ok ? 'is-ok' : 'is-partial') + '"><span aria-hidden="true">' + (ok ? '✓ ' : '⚠ ') + '</span>' +
                        esc(ok ? S.gridRangeOk : S.gridRangePartial) + '</span>';
                }
            }
            var cap = !room.fitsGuests ? '<span class="rw-cal-cap">' + esc(fmt(S.gridPriceCap, room.priceGuests)) + '</span>' : '';
            var cells = room.nights.map(function (n) {
                var d = parseDate(n.date);
                var pending = calPick && calPick.roomId === String(room.id) && iso(calPick.date) === n.date;
                var dateLabel = fmtDate(d, { weekday: 'short', day: 'numeric', month: 'long' });
                if (n.status === 'available') {
                    return '<td><button type="button" class="rw-cal-cell is-available' + (pending ? ' is-pending' : '') + '" data-cal-date="' + n.date + '" data-cal-room="' + esc(String(room.id)) + '"' +
                        ' aria-label="' + esc(room.name + ', ' + dateLabel + ': ' + S.available + ', ' + money(n.price)) + '" aria-pressed="' + (pending ? 'true' : 'false') + '">' +
                        '<span class="rw-cal-price">' + esc(shortMoney(n.price)) + '</span></button></td>';
                }
                var label = n.status === 'closed' ? S.closed : S.booked;
                var glyph = n.status === 'closed' ? '⊘' : '✕';
                return '<td><span class="rw-cal-cell is-' + n.status + '" title="' + esc(label) + '">' +
                    '<span aria-hidden="true">' + glyph + '</span><span class="visually-hidden">' + esc(room.name + ', ' + dateLabel + ': ' + label) + '</span></span></td>';
            }).join('');
            return '<tr><th scope="row" class="rw-cal-roomcol"><span class="rw-cal-roomname">' + esc(room.name) + '</span>' + cap + rangeNote + '</th>' + cells + '</tr>';
        }).join('');

        els.calGrid.innerHTML = '<table class="rw-cal-table"><caption class="visually-hidden">' + esc(els.calRange.textContent) + '</caption>' +
            '<thead><tr>' + head + '</tr></thead><tbody>' + body + '</tbody></table>';
        els.calGrid.querySelectorAll('[data-cal-date]').forEach(function (b) {
            b.addEventListener('click', function () { pickCalendarDate(b.dataset.calDate, b.dataset.calRoom); });
        });
    }

    function shortMoney(v) {
        return window.MoneyFormat.display(v);
    }

    // İlk tıklama giriş gecesini, ikinci tıklama son geceyi seçer (çıkış = son gece + 1). Tarih alanları
    // ve arama parametreleri bununla senkron; farklı oda satırına geçilirse yeni seçim başlar.
    function pickCalendarDate(dateStr, roomId) {
        var d = parseDate(dateStr);
        if (!calPick || calPick.roomId !== roomId || d < calPick.date) {
            calPick = { date: d, roomId: roomId };
            els.calHint.textContent = fmt(S.gridPickCheckout, fmtDate(d));
            renderCalendar();
            focusCalendarDate(dateStr, roomId);
            return;
        }
        var ci = calPick.date, co = addDays(d, 1);
        calPick = null;
        els.checkIn.value = iso(ci);
        els.checkOut.min = iso(addDays(ci, 1));
        els.checkOut.value = iso(co);
        onParamsChanged();
        els.calHint.textContent = fmt(S.nightsSummary, dayDiff(ci, co), fmtDate(ci), fmtDate(co));
        focusCalendarDate(dateStr, roomId);
    }

    function focusCalendarDate(dateStr, roomId) {
        var buttons = els.calGrid.querySelectorAll('[data-cal-date]');
        for (var i = 0; i < buttons.length; i++) {
            if (buttons[i].dataset.calDate === dateStr && buttons[i].dataset.calRoom === roomId) {
                buttons[i].focus();
                break;
            }
        }
    }

    // ===== ANA EYLEM ÇUBUKLARI (mobil alt bar + masaüstü özet) / ÖZET =====
    // İkisi de adımın kendi ana düğmesinin kısayoludur: etiket ve etkinlik ondan okunur, tıklama
    // ona iletilir. Mobilde sabit alt bar, masaüstünde yapışkan özet panelindeki düğme görünür.
    function updateActionBars() {
        var label = Text.nextLabel(state.step, extrasStepVisible(), selectedPayment(), S);
        var primary = panelPrimary();
        var off = !primary || primary.disabled;
        [els.mobileAction, els.summaryAction].forEach(function (b) {
            if (!b) return;
            b.textContent = label;
            b.disabled = off;
        });
    }
    els.mobileAction.addEventListener('click', runPanelPrimary);
    if (els.summaryAction) els.summaryAction.addEventListener('click', runPanelPrimary);

    function openMobileSummary() {
        document.body.classList.add('rw-summary-open');
        els.mobileToggle.setAttribute('aria-expanded', 'true');
        $('rwSummaryTitle').setAttribute('tabindex', '-1');
        $('rwSummaryTitle').focus();
    }
    function closeMobileSummary() {
        if (!document.body.classList.contains('rw-summary-open')) return;
        document.body.classList.remove('rw-summary-open');
        els.mobileToggle.setAttribute('aria-expanded', 'false');
    }
    els.mobileToggle.addEventListener('click', function () {
        if (document.body.classList.contains('rw-summary-open')) { closeMobileSummary(); els.mobileToggle.focus(); }
        else openMobileSummary();
    });
    els.summaryClose.addEventListener('click', function () { closeMobileSummary(); els.mobileToggle.focus(); });
    document.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && document.body.classList.contains('rw-summary-open')) { closeMobileSummary(); els.mobileToggle.focus(); }
    });

    // Klavye açıkken (mobilde metin alanına odak) alt bar gizlenir: alanları ve hataları örtmez.
    document.addEventListener('focusin', function (e) {
        var t = e.target;
        if (t && t.matches && t.matches('input:not([type=checkbox]):not([type=radio]), textarea, select')) document.body.classList.add('rw-typing');
    });
    document.addEventListener('focusout', function () {
        setTimeout(function () {
            var a = document.activeElement;
            if (!a || !a.matches || !a.matches('input:not([type=checkbox]):not([type=radio]), textarea, select')) document.body.classList.remove('rw-typing');
        }, 50);
    });

    // ===== BAŞLANGIÇ =====
    syncCounters();
    updateDatesHelp();
    renderSummary();
    renderProgress();
    if (cfg.autoSearch && validateDates(false)) {
        runSearch({ focus: false });
    } else {
        openCalendar(); // müsaitlik ve fiyat tarih seçilirken görünür
    }

    // Test ve hata ayıklama için salt okunur durum (kişisel veri içermez).
    window.__rwState = function () {
        return {
            step: state.step, maxStep: state.maxStep, quoteState: state.quoteState,
            total: state.quote ? state.quote.total : null,
            selection: state.selection ? state.selection.rooms.map(function (r) {
                return { id: r.id, adults: r.guestCount, children: r.childCount, ratePlanId: r.ratePlanId };
            }) : null,
            extras: Object.keys(state.selectedExtras)
        };
    };
})();

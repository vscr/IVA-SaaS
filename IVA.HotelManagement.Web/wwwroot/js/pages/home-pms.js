// ===== ANA SAYFA — müsaitlik arama çubuğu =====
// Tarihler Y-m-d olarak gönderilir (rezervasyon formunun beklediği biçim), kullanıcıya
// dile uygun d.m.Y gösterilir. Çıkış tarihi her zaman girişten en az bir gün sonradır.
(function () {
    var form = document.getElementById('heroSearch');
    if (!form || typeof flatpickr === 'undefined') return;

    var lang = window.IVA_LANG || 'tr';
    var locale = lang === 'tr' ? flatpickr.l10ns.tr
        : lang === 'ar' ? flatpickr.l10ns.ar
        : flatpickr.l10ns.default;

    var checkInEl = document.getElementById('heroCheckIn');
    var checkOutEl = document.getElementById('heroCheckOut');

    function addDays(date, days) {
        var d = new Date(date);
        d.setDate(d.getDate() + days);
        return d;
    }

    var common = {
        dateFormat: 'Y-m-d',
        altInput: true,
        altFormat: 'd.m.Y',
        locale: locale,
        disableMobile: true,
        allowInput: false
    };

    var checkOutPicker = flatpickr(checkOutEl, Object.assign({}, common, {
        minDate: checkOutEl.dataset.minDate
    }));

    flatpickr(checkInEl, Object.assign({}, common, {
        minDate: checkInEl.dataset.minDate,
        onChange: function (selectedDates) {
            if (!selectedDates.length) return;
            var next = addDays(selectedDates[0], 1);
            checkOutPicker.set('minDate', next);
            var current = checkOutPicker.selectedDates[0];
            if (!current || current < next) {
                checkOutPicker.setDate(next, false);
            }
            checkOutPicker.open();
        }
    }));

    // altInput görünür alan olduğu için tarayıcının "required" uyarısı gizli alana düşer
    // ve görünmez; boş tarihte seçiciyi açarak kullanıcıyı yönlendiriyoruz.
    form.addEventListener('submit', function (e) {
        if (!checkInEl.value) {
            e.preventDefault();
            checkInEl._flatpickr.open();
        } else if (!checkOutEl.value) {
            e.preventDefault();
            checkOutPicker.open();
        }
    });
})();

// ===== HERO SLIDER (25.09.2026) =====
// Slaytlar üst üste durur, etkin olan görünür (CSS geçişi). 6 sn'de bir ilerler; üzerine
// gelindiğinde, içinde odak varken, sekme gizliyken ve "hareketi azalt" tercihinde durur.
(function () {
    var root = document.getElementById('heroSlider');
    if (!root) return;
    var slides = Array.prototype.slice.call(root.querySelectorAll('.hero-slide'));
    if (slides.length < 2) return;

    var dots = Array.prototype.slice.call(root.querySelectorAll('[data-hero-dot]'));
    var isRtl = document.documentElement.dir === 'rtl';
    var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    var interval = 6000;
    var index = 0;
    var timer = null;
    var paused = false;

    function go(next) {
        index = (next + slides.length) % slides.length;
        slides.forEach(function (s, i) {
            var active = i === index;
            s.classList.toggle('is-active', active);
            s.setAttribute('aria-hidden', active ? 'false' : 'true');
        });
        dots.forEach(function (d, i) {
            d.classList.toggle('is-active', i === index);
            d.setAttribute('aria-current', i === index ? 'true' : 'false');
        });
    }

    function stop() { if (timer) { clearInterval(timer); timer = null; } }
    function start() {
        stop();
        if (reduceMotion || paused || document.hidden) return;
        timer = setInterval(function () { go(index + 1); }, interval);
    }
    function userGo(next) { go(next); start(); }

    var prev = root.querySelector('[data-hero-prev]');
    var next = root.querySelector('[data-hero-next]');
    if (prev) prev.addEventListener('click', function () { userGo(index - 1); });
    if (next) next.addEventListener('click', function () { userGo(index + 1); });
    dots.forEach(function (d) {
        d.addEventListener('click', function () { userGo(parseInt(d.dataset.heroDot, 10)); });
    });

    root.addEventListener('mouseenter', function () { paused = true; stop(); });
    root.addEventListener('mouseleave', function () { paused = false; start(); });
    root.addEventListener('focusin', function () { paused = true; stop(); });
    root.addEventListener('focusout', function (e) {
        if (!root.contains(e.relatedTarget)) { paused = false; start(); }
    });
    document.addEventListener('visibilitychange', start);

    // Dokunmatik kaydırma (yatay 50px+). Form alanlarındaki dokunuşlar sayılmaz.
    var startX = null;
    root.addEventListener('touchstart', function (e) {
        startX = e.target.closest('form') ? null : e.touches[0].clientX;
    }, { passive: true });
    root.addEventListener('touchend', function (e) {
        if (startX === null) return;
        var dx = e.changedTouches[0].clientX - startX;
        startX = null;
        if (Math.abs(dx) < 50) return;
        var forward = dx < 0;
        if (isRtl) forward = !forward;
        userGo(index + (forward ? 1 : -1));
    }, { passive: true });

    go(0);
    start();
})();

// ===== YATAY RAY (oda slider'ı) =====
// Yerel yatay kaydırma + scroll-snap; oklar bir kart genişliği kaydırır, uçlarda pasifleşir.
// Ayrıca belirli aralıkla kendiliğinden ilerler (aşağıda "Otomatik kaydırma").
// RTL'de scrollLeft negatiftir, "ileri" sola doğrudur.
(function () {
    document.querySelectorAll('.rail').forEach(function (rail) {
        var prev = document.querySelector('[data-rail-prev="' + rail.id + '"]');
        var next = document.querySelector('[data-rail-next="' + rail.id + '"]');
        var isRtl = getComputedStyle(rail).direction === 'rtl';

        // Çok satırlı düzende (masaüstü, .rail-rows-3) bir "sayfa" (3 sütun) ilerlenir; sayfa
        // içindeki sıra korunur. Tek satırda bir kart.
        var multiRow = rail.classList.contains('rail-rows-3') && window.matchMedia
            ? window.matchMedia('(min-width: 992px)') : null;

        function step() {
            var gap = parseFloat(getComputedStyle(rail).columnGap) || 0;
            if (multiRow && multiRow.matches) return rail.clientWidth + gap;
            var item = rail.querySelector('.rail-item');
            if (!item) return rail.clientWidth;
            return item.getBoundingClientRect().width + gap;
        }

        function update() {
            var max = rail.scrollWidth - rail.clientWidth;
            var pos = Math.abs(rail.scrollLeft);
            if (prev) prev.disabled = pos <= 2;
            if (next) next.disabled = pos >= max - 2;
        }

        function move(dir) {
            rail.scrollBy({ left: dir * step() * (isRtl ? -1 : 1), behavior: 'smooth' });
        }

        if (prev) prev.addEventListener('click', function () { move(-1); markUser(); });
        if (next) next.addEventListener('click', function () { move(1); markUser(); });
        rail.addEventListener('scroll', update, { passive: true });
        window.addEventListener('resize', update);
        update();

        // ----- Otomatik kaydırma (25.09.2026) -----
        // AUTO_MS'de bir kart ilerler, sonda başa döner. Üzerine gelindiğinde, içinde odak
        // varken, ray ekranda değilken, sekme gizliyken ve "hareketi azalt" tercihinde durur.
        // Kullanıcı okla/dokunarak/tekerlekle kaydırdıysa bir tur bekler, kaydırmayla yarışmaz.
        var AUTO_MS = 5000;
        var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        if (reduceMotion) return;

        var hoverRoot = rail.closest('.rail-wrap') || rail;
        var hovered = false;
        var focused = false;
        var inView = true;
        var lastUser = 0;

        function markUser() { lastUser = Date.now(); }

        function tick() {
            if (hovered || focused || !inView || document.hidden) return;
            if (Date.now() - lastUser < AUTO_MS) return;

            var max = rail.scrollWidth - rail.clientWidth;
            if (max <= 2) return;                      // tüm kartlar zaten görünüyor
            if (Math.abs(rail.scrollLeft) >= max - 2) {
                rail.scrollTo({ left: 0, behavior: 'smooth' });   // RTL'de de başlangıç 0
            } else {
                move(1);
            }
        }

        hoverRoot.addEventListener('mouseenter', function () { hovered = true; });
        hoverRoot.addEventListener('mouseleave', function () { hovered = false; markUser(); });
        hoverRoot.addEventListener('focusin', function () { focused = true; });
        hoverRoot.addEventListener('focusout', function (e) {
            if (!hoverRoot.contains(e.relatedTarget)) { focused = false; markUser(); }
        });
        ['pointerdown', 'touchstart', 'wheel'].forEach(function (type) {
            rail.addEventListener(type, markUser, { passive: true });
        });

        if ('IntersectionObserver' in window) {
            new IntersectionObserver(function (entries) {
                inView = entries[0].isIntersecting;
                if (inView) markUser();                // görünür olunca hemen kaymasın
            }, { threshold: 0.35 }).observe(rail);
        }

        setInterval(tick, AUTO_MS);
    });
})();

// Eski /#contact bağlantılarını dilin İletişim sayfasına yönlendir.
if (window.location.hash === '#contact') {
    var contactLink = document.querySelector('[data-contact-page]');
    if (contactLink) window.location.replace(contactLink.href);
}

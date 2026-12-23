// ===== MİSAFİR SİTESİ EFEKTLERİ (docs/GUEST_HEADER_EFFECTS.md §3) =====
// Kendi kodumuz, kütüphane yok. Yalnız _Layout yükler (_BookingLayout'ta dekoratif efekt yok).
//   • Kaydırınca belirme: [data-reveal="up|left|right"] ve [data-reveal-children] (CMS blokları). Tek
//     IntersectionObserver; aynı anda görünenler 80 ms arayla. Gizleme yalnız html.js-reveal varken ve yalnız ilk
//     açılışta ekranın ALTINDA kalan öğelerde: ilk ekrandaki içerik hiç gizlenmez (titreme yok, LCP etkilenmez),
//     JavaScript ya da IntersectionObserver yoksa hiçbir şey gizlenmez.
//   • Parallax: [data-parallax] (hero, kapak görselli başlık bandı) --parallax-y; en çok yüksekliğin %15'i,
//     requestAnimationFrame; telefonda ve "hareketi azalt" tercihinde kapalı.
//   • Yukarı çık: 600 px'ten sonra belirir; halka sayfa ilerlemesini gösterir.
// Saf kurallar window.IvaEffects'te (node testleri: IVA.HotelManagement.Tests/js/site-effects.test.js).
(function () {
    'use strict';

    var Effects = {
        STAGGER_MS: 80,
        MAX_STAGGER: 5,
        PARALLAX_FACTOR: 0.15,
        BACK_TO_TOP_AFTER: 600,

        // Belirme/parallax/yakınlaşma yalnız hareket tercihi izin veriyorsa; belirme ayrıca IntersectionObserver ister.
        revealEnabled: function (env) { return !!env.intersectionObserver && !env.reducedMotion; },
        parallaxEnabled: function (env) { return !env.reducedMotion && !env.phone; },

        // İlk açılışta yalnız ekranın altında kalan öğe gizlenir (üstteki ve ekrandaki görünür kalır).
        startsHidden: function (rect, viewportHeight) { return rect.top >= viewportHeight; },

        // Aynı anda görünen öğelerin sırası → gecikme (ms), en çok 5 adım.
        delay: function (order) { return Math.min(Math.max(order, 0), Effects.MAX_STAGGER) * Effects.STAGGER_MS; },

        // Sayfanın başındaki geniş görsel: kaydırılan mesafenin %15'i kadar aşağı, en çok yüksekliğin %15'i.
        parallaxOffset: function (scrollY, top, height, factor) {
            if (!(height > 0)) return 0;
            var f = factor == null ? Effects.PARALLAX_FACTOR : factor;
            var travelled = Math.min(Math.max(scrollY - top, 0), height);
            return Math.round(travelled * f * 10) / 10;
        },

        progress: function (scrollY, scrollHeight, viewportHeight) {
            var max = scrollHeight - viewportHeight;
            if (!(max > 0)) return 0;
            return Math.min(1, Math.max(0, scrollY / max));
        },

        showBackToTop: function (scrollY) { return scrollY > Effects.BACK_TO_TOP_AFTER; }
    };

    window.IvaEffects = Effects;
    if (typeof document === 'undefined' || !document.querySelectorAll) return;

    var root = document.documentElement;
    function media(query) { return window.matchMedia ? window.matchMedia(query) : { matches: false }; }
    var reduceMq = media('(prefers-reduced-motion: reduce)');
    var phoneMq = media('(max-width: 767.98px)');

    // ----- Kaydırınca belirme -----
    (function reveal() {
        var items = Array.prototype.slice.call(document.querySelectorAll('[data-reveal]'));
        document.querySelectorAll('[data-reveal-children]').forEach(function (parent) {
            Array.prototype.forEach.call(parent.children, function (child) {
                if (!child.hasAttribute('data-reveal')) { child.setAttribute('data-reveal', 'up'); items.push(child); }
            });
        });
        if (!items.length) return;
        var env = { intersectionObserver: 'IntersectionObserver' in window, reducedMotion: reduceMq.matches };
        if (!Effects.revealEnabled(env)) return;

        var viewport = window.innerHeight || root.clientHeight;
        var pending = items.filter(function (el) { return Effects.startsHidden(el.getBoundingClientRect(), viewport); });
        if (!pending.length) return;

        root.classList.add('js-reveal');
        pending.forEach(function (el) { el.classList.add('reveal-pending'); });

        var observer = new IntersectionObserver(function (entries) {
            var order = 0;
            entries.forEach(function (entry) {
                if (!entry.isIntersecting) return;
                var el = entry.target;
                observer.unobserve(el);
                var wait = Effects.delay(order++);
                el.style.setProperty('--reveal-delay', wait + 'ms');
                el.classList.add('reveal-run');
                el.classList.remove('reveal-pending');
                // Geçiş bitince öğenin kendi geçişleri (hover vb.) geri gelir.
                setTimeout(function () {
                    el.classList.remove('reveal-run');
                    el.style.removeProperty('--reveal-delay');
                }, wait + 900);
            });
        }, { rootMargin: '0px 0px -8% 0px', threshold: 0.12 });
        pending.forEach(function (el) { observer.observe(el); });
    })();

    // ----- Parallax -----
    (function parallax() {
        var els = Array.prototype.slice.call(document.querySelectorAll('[data-parallax]'));
        if (!els.length) return;
        var tops = [];
        var ticking = false;
        var active = false;

        function measure() {
            var y = window.scrollY;
            tops = els.map(function (el) { return el.getBoundingClientRect().top + y; });
        }
        function update() {
            ticking = false;
            if (!active) return;
            var y = window.scrollY;
            els.forEach(function (el, i) {
                var h = el.offsetHeight;
                if (y > tops[i] + h) return;
                el.style.setProperty('--parallax-y', Effects.parallaxOffset(y, tops[i], h) + 'px');
            });
        }
        function onScroll() { if (active && !ticking) { ticking = true; window.requestAnimationFrame(update); } }
        function setup() {
            active = Effects.parallaxEnabled({ reducedMotion: reduceMq.matches, phone: phoneMq.matches });
            els.forEach(function (el) {
                el.classList.toggle('is-parallax', active);
                if (!active) el.style.removeProperty('--parallax-y');
            });
            if (active) { measure(); update(); }
        }

        window.addEventListener('scroll', onScroll, { passive: true });
        window.addEventListener('resize', function () { setup(); }, { passive: true });
        [reduceMq, phoneMq].forEach(function (mq) {
            if (mq.addEventListener) mq.addEventListener('change', setup);
            else if (mq.addListener) mq.addListener(setup);
        });
        setup();
    })();

    // ----- Yukarı çık + ilerleme halkası -----
    (function backToTop() {
        var button = document.getElementById('backToTop');
        if (!button) return;
        var bar = button.querySelector('.sticky-top-ring-bar');
        var ticking = false;

        function update() {
            ticking = false;
            var y = window.scrollY;
            button.classList.toggle('d-none', !Effects.showBackToTop(y));
            if (bar) {
                var p = Effects.progress(y, root.scrollHeight, window.innerHeight);
                bar.style.strokeDashoffset = String(Math.round((1 - p) * 1000) / 10);
            }
        }
        window.addEventListener('scroll', function () {
            if (!ticking) { ticking = true; window.requestAnimationFrame(update); }
        }, { passive: true });
        button.addEventListener('click', function () {
            window.scrollTo({ top: 0, behavior: reduceMq.matches ? 'auto' : 'smooth' });
            var target = document.querySelector('.site-brand');
            if (target) target.focus({ preventScroll: true });
        });
        update();
    })();
})();

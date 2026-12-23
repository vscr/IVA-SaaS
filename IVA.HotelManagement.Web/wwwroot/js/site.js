// ===== HOTEL MANAGEMENT - Main JavaScript =====

// Smooth scroll for anchor links
document.querySelectorAll('a[href^="#"]').forEach(anchor => {
    anchor.addEventListener('click', function (e) {
        e.preventDefault();
        const target = document.querySelector(this.getAttribute('href'));
        if (target) {
            const navbarHeight = document.getElementById('mainNavbar').offsetHeight;
            const targetPosition = target.getBoundingClientRect().top + window.scrollY - navbarHeight;
            window.scrollTo({
                top: targetPosition,
                behavior: 'smooth'
            });
        }
    });
});

// ===== ÜST MENÜ (docs/GUEST_HEADER_EFFECTS.md §2) =====
// Durum (_SiteHeader, site-header.css): 10 px'ten sonra .is-scrolled (dolu zemin, alçak çubuk); aşağı kaydırırken
// .is-hidden, yukarı kaydırınca geri gelir. Sayfanın başında, odak menüdeyken, açılır menü ya da telefon katmanı
// açıkken menü hiç gizlenmez. Hero'su olmayan sayfada .is-solid sunucudan gelir. Saf kurallar window.IvaHeader'da
// (node testleri: IVA.HotelManagement.Tests/js/site-header.test.js).
window.IvaHeader = (function () {
    var SCROLLED_AT = 10;   // px: dolu zemine geçiş
    var HIDE_AFTER = 160;   // px: bundan yukarıda menü hep görünür
    var TOLERANCE = 6;      // px: küçük titreşimler yön değiştirmez

    // state: { anchor: son yön değişimindeki konum, hidden }
    function next(state, y, locked) {
        y = Math.max(0, y || 0);
        var scrolled = y > SCROLLED_AT;
        if (locked || y <= HIDE_AFTER) return { anchor: y, hidden: false, scrolled: scrolled };
        var delta = y - state.anchor;
        if (Math.abs(delta) < TOLERANCE) return { anchor: state.anchor, hidden: state.hidden, scrolled: scrolled };
        return { anchor: y, hidden: delta > 0, scrolled: scrolled };
    }

    // Açılır menü ekrandan taşacaksa öbür kenara hizalanır (RTL'de soldan taşma).
    function shouldFlip(rect, viewportWidth, rtl) {
        var margin = 8;
        return rtl ? rect.left < margin : rect.right > viewportWidth - margin;
    }

    // Açılır menüde ok tuşları: Down/Up sarar, Home/End uçlara; diğer tuşlarda -1.
    function moveIndex(current, key, count) {
        if (count <= 0) return -1;
        if (key === 'ArrowDown') return current < 0 ? 0 : (current + 1) % count;
        if (key === 'ArrowUp') return current < 0 ? count - 1 : (current - 1 + count) % count;
        if (key === 'Home') return 0;
        if (key === 'End') return count - 1;
        return -1;
    }

    // Katmanda Tab: sondan başa, baştan sona sarar; araya müdahale yok (-1).
    function trapIndex(current, count, shift) {
        if (count <= 0) return -1;
        if (current < 0) return shift ? count - 1 : 0;
        if (shift && current === 0) return count - 1;
        if (!shift && current === count - 1) return 0;
        return -1;
    }

    // Tanıtım şeridi (docs/GUEST_ROOM_CARDS.md §5) akışta, menünün üstünde: menü şeridin altından başlar, şerit
    // kaydırıldıkça yukarı oturur. Şerit yoksa (yükseklik 0) hep 0.
    function headerTop(stripHeight, y) {
        var h = Math.max(0, Math.round(stripHeight || 0));
        return Math.max(0, h - Math.max(0, Math.round(y || 0)));
    }

    return { next: next, shouldFlip: shouldFlip, moveIndex: moveIndex, trapIndex: trapIndex, headerTop: headerTop,
        SCROLLED_AT: SCROLLED_AT, HIDE_AFTER: HIDE_AFTER, TOLERANCE: TOLERANCE };
})();

(function () {
    if (typeof document === 'undefined' || !document.getElementById) return;
    var header = document.getElementById('mainNavbar');
    if (!header || !header.hasAttribute('data-site-header')) return;
    var H = window.IvaHeader;
    var root = document.documentElement;
    var solid = header.classList.contains('is-solid');
    var overlay = document.getElementById('siteOverlay');
    var state = { anchor: window.scrollY, hidden: false };
    var ticking = false;
    var dropdowns = [];
    var demoStrip = document.querySelector ? document.querySelector('[data-demo-notice]') : null;
    var demoHeight = 0;

    function measureDemo() {
        if (!demoStrip) return;
        demoHeight = demoStrip.offsetHeight;
        document.body.style.setProperty('--site-demo-h', demoHeight + 'px');
    }

    function locked() {
        return header.contains(document.activeElement)
            || root.classList.contains('site-overlay-open')
            || dropdowns.some(function (d) { return d.isOpen(); });
    }

    function apply() {
        ticking = false;
        state = H.next(state, window.scrollY, locked());
        header.classList.toggle('is-scrolled', state.scrolled);
        if (!solid) header.classList.toggle('is-transparent', !state.scrolled);
        header.classList.toggle('is-hidden', state.hidden);
        placeBelowDemo();
    }

    // Şerit görünürken menünün yeri her kaydırmada hemen (karede gecikmeden) güncellenir; aksi halde arada boşluk titrer.
    function placeBelowDemo() {
        if (demoStrip) header.style.setProperty('--site-header-top', H.headerTop(demoHeight, window.scrollY) + 'px');
    }

    window.addEventListener('scroll', function () {
        placeBelowDemo();
        if (!ticking) { ticking = true; window.requestAnimationFrame(apply); }
    }, { passive: true });
    // Klavyeyle menüye dönülürse (Shift+Tab) gizli menü hemen görünür.
    header.addEventListener('focusin', function () {
        if (state.hidden) { state = { anchor: window.scrollY, hidden: false }; header.classList.remove('is-hidden'); }
    });
    if (demoStrip) {
        measureDemo();
        window.addEventListener('resize', function () {
            measureDemo();
            if (!ticking) { ticking = true; window.requestAnimationFrame(apply); }
        });
    }
    apply();

    // ----- Açılır menüler (Keşfet, dil): fareyle üzerine gelince, tıklayınca ve klavyeyle -----
    var hoverMq = window.matchMedia ? window.matchMedia('(hover: hover) and (pointer: fine)') : null;
    var rtl = root.dir === 'rtl';

    header.querySelectorAll('[data-site-dropdown]').forEach(function (item) {
        var toggle = item.querySelector('[data-site-dropdown-toggle]');
        var menu = item.querySelector('.site-dropdown-menu');
        if (!toggle || !menu) return;
        var closeTimer = null;

        function links() { return Array.prototype.slice.call(menu.querySelectorAll('a')); }
        function isOpen() { return toggle.getAttribute('aria-expanded') === 'true'; }
        function open() {
            clearTimeout(closeTimer);
            if (isOpen()) return;
            dropdowns.forEach(function (d) { if (d.item !== item) d.close(false); });
            item.classList.remove('is-flipped');
            menu.hidden = false;
            toggle.setAttribute('aria-expanded', 'true');
            if (H.shouldFlip(menu.getBoundingClientRect(), root.clientWidth, rtl)) item.classList.add('is-flipped');
        }
        function close(returnFocus) {
            clearTimeout(closeTimer);
            if (!isOpen()) return;
            menu.hidden = true;
            toggle.setAttribute('aria-expanded', 'false');
            if (returnFocus) toggle.focus();
        }
        function focusAt(index) { var l = links(); if (l[index]) l[index].focus(); }

        dropdowns.push({ item: item, isOpen: isOpen, close: close });

        toggle.addEventListener('click', function () { if (isOpen()) close(false); else open(); });
        toggle.addEventListener('keydown', function (e) {
            if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                e.preventDefault();
                open();
                focusAt(H.moveIndex(-1, e.key, links().length));
            } else if (e.key === 'Escape' && isOpen()) {
                e.preventDefault();
                close(true);
            }
        });
        menu.addEventListener('keydown', function (e) {
            var l = links();
            var index = H.moveIndex(l.indexOf(document.activeElement), e.key, l.length);
            if (index >= 0) { e.preventDefault(); l[index].focus(); }
            else if (e.key === 'Escape') { e.preventDefault(); close(true); }
        });
        item.addEventListener('focusout', function (e) {
            if (!item.contains(e.relatedTarget)) close(false);
        });
        item.addEventListener('mouseenter', function () { if (hoverMq && hoverMq.matches) open(); });
        item.addEventListener('mouseleave', function () {
            if (!hoverMq || !hoverMq.matches) return;
            clearTimeout(closeTimer);
            closeTimer = setTimeout(function () {
                if (!item.contains(document.activeElement)) close(false);
            }, 200);
        });
    });

    document.addEventListener('click', function (e) {
        dropdowns.forEach(function (d) { if (!d.item.contains(e.target)) d.close(false); });
    });

    // ----- Telefon katmanı: odak içeride kalır, Esc ve dış tık kapatır, odak menü düğmesine döner -----
    // ----- Sığma denetimi: bağlantılar tek satıra sığmıyorsa masaüstünde de menü düğmesi (.is-crowded) -----
    var inner = header.querySelector('.site-header-inner');
    var nav = header.querySelector('.site-nav');
    function fit() {
        if (!inner || !nav) return;
        header.classList.remove('is-crowded');
        if (getComputedStyle(nav).display === 'none') return;
        header.classList.toggle('is-crowded', inner.scrollWidth > inner.clientWidth + 1);
    }
    fit();
    window.addEventListener('resize', fit, { passive: true });
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(fit);

    var opener = header.querySelector('[data-site-overlay-open]');
    if (!overlay || !opener) return;
    var closeBtn = overlay.querySelector('[data-site-overlay-close]');
    var desktopMq = window.matchMedia ? window.matchMedia('(min-width: 992px)') : null;

    function focusables() {
        return Array.prototype.slice.call(overlay.querySelectorAll('a[href], button:not([disabled])'))
            .filter(function (el) { return el.offsetParent !== null || el === document.activeElement; });
    }
    function openOverlay() {
        overlay.hidden = false;
        root.classList.add('site-overlay-open');
        opener.setAttribute('aria-expanded', 'true');
        window.requestAnimationFrame(function () { overlay.classList.add('is-open'); });
        (closeBtn || focusables()[0]).focus();
        document.addEventListener('keydown', onKey, true);
    }
    function closeOverlay(returnFocus) {
        if (overlay.hidden) return;
        overlay.classList.remove('is-open');
        overlay.hidden = true;
        root.classList.remove('site-overlay-open');
        opener.setAttribute('aria-expanded', 'false');
        document.removeEventListener('keydown', onKey, true);
        if (returnFocus !== false) opener.focus();
    }
    function onKey(e) {
        if (e.key === 'Escape') { e.preventDefault(); closeOverlay(true); return; }
        if (e.key !== 'Tab') return;
        var items = focusables();
        var index = H.trapIndex(items.indexOf(document.activeElement), items.length, e.shiftKey);
        if (index >= 0) { e.preventDefault(); items[index].focus(); }
    }

    opener.addEventListener('click', openOverlay);
    if (closeBtn) closeBtn.addEventListener('click', function () { closeOverlay(true); });
    overlay.addEventListener('click', function (e) {
        if (e.target === overlay || e.target.classList.contains('site-overlay-inner')) closeOverlay(true);
        else if (e.target.closest('a[href]')) closeOverlay(false);
    });
    if (desktopMq) {
        var onDesktop = function () { if (desktopMq.matches && !header.classList.contains('is-crowded')) closeOverlay(false); };
        if (desktopMq.addEventListener) desktopMq.addEventListener('change', onDesktop);
        else if (desktopMq.addListener) desktopMq.addListener(onDesktop);
    }
})();

// ===== YÜZEN DÜĞMELER (telefon) =====
// Ana sayfada arama formu ekrandayken yüzen telefon/WhatsApp düğmeleri arama düğmesiyle örtüşüyordu
// (THEME_REDESIGN §9): form görünür olduğu sürece gizlenir, ekrandan çıkınca görünür. Gizleme yalnız dar
// ekranda CSS ile uygulanır (.is-over-hero). Ana sayfada sınıf sunucudan gelir (ilk karede de gizli);
// IntersectionObserver yoksa kaldırılır, JavaScript kapalıysa <noscript> stili düğmeleri gösterir.
(function () {
    const search = document.querySelector('.hero-search');
    const buttons = document.querySelector('.sticky-contact-buttons');
    if (!buttons) return;
    if (!search || !('IntersectionObserver' in window)) {
        buttons.classList.remove('is-over-hero');
        return;
    }
    new IntersectionObserver(entries => {
        entries.forEach(entry => buttons.classList.toggle('is-over-hero', entry.isIntersecting));
    }).observe(search);
})();


// ===== DÖVİZ KURLARI =====
window.exchangeRates = { usd: 0, sar: 0, updatedAt: '' };

const exchangeRatesReady = (async function loadExchangeRates() {
    if (document.currentScript?.dataset.exchangeRatesEnabled !== 'true') return;
    try {
        const resp = await fetch('/Admin/ExchangeRate/Rates', { signal: AbortSignal.timeout(1500), cache: 'no-store' });
        if (!resp.ok) return;
        const data = await resp.json();
        window.exchangeRates = {
            usd: parseFloat(data.usd) || 0,
            sar: parseFloat(data.sar) || 0,
            updatedAt: data.updatedAt || ''
        };
    } catch (e) {
        // Kur alınamazsa sessizce geç — TL fiyatları normal gösterilir
    }
})();

// TL tutarı ortak tr-TR gösterimiyle; döviz karşılığı eskisi gibi dile göre.
// lang: 'tr' | 'en' | 'ar'
// tlAmount: number (TL cinsinden)
window.formatPrice = function (tlAmount, lang, currencySymbol) {
    var tlFormatted = currencySymbol + window.MoneyFormat.display(tlAmount);

    if (lang === 'tr' || !tlAmount) return tlFormatted;

    var rates = window.exchangeRates;
    if (lang === 'en' && rates.usd > 0) {
        var usdAmount = Math.round(tlAmount * rates.usd);
        return tlFormatted + ' <span class="price-fx">(~$' + usdAmount.toLocaleString('en-US') + ')</span>';
    }
    if (lang === 'ar' && rates.sar > 0) {
        var sarAmount = Math.round(tlAmount * rates.sar);
        return tlFormatted + ' <span class="price-fx">(~&#xFDFC;' + sarAmount.toLocaleString('ar-SA') + ')</span>';
    }

    return tlFormatted;
};

// ===== SAYFA FİYATLARINA DÖVİZ ETİKETİ EKLE =====
// data-tl-price attribute'u olan elementlere dile göre döviz karşılığı ekler
function applyExchangeRatesToPage(lang) {
    if (lang === 'tr') return; // TR'de değişiklik yok

    document.querySelectorAll('[data-tl-price]').forEach(function (el) {
        var tlPrice = parseFloat(el.getAttribute('data-tl-price'));
        if (!tlPrice || isNaN(tlPrice)) return;
        if (el.getAttribute('data-fx-applied')) return; // tekrar ekleme

        var rates = window.exchangeRates;
        var fxHtml = '';

        if (lang === 'en' && rates.usd > 0) {
            var usd = Math.round(tlPrice * rates.usd);
            fxHtml = ' <span class="price-fx">(~$' + usd.toLocaleString('en-US') + ')</span>';
        } else if (lang === 'ar' && rates.sar > 0) {
            var sar = Math.round(tlPrice * rates.sar);
            fxHtml = ' <span class="price-fx">(~&#xFDFC;' + sar.toLocaleString('ar-SA') + ')</span>';
        }

        if (fxHtml) {
            el.innerHTML = el.innerHTML + fxHtml;
            el.setAttribute('data-fx-applied', '1');
        }
    });
}

// Kurlar yüklendikten sonra sayfaya uygula
document.addEventListener('DOMContentLoaded', function () {
    // window.APP_LANG view'dan set edilmeli
    var lang = window.APP_LANG || 'tr';
    if (lang === 'tr') return;

    exchangeRatesReady.then(function () { applyExchangeRatesToPage(lang); });
});

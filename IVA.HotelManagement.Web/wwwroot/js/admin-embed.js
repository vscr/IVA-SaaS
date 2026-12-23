// Gömülü panel sayfası (Heritage, T3c): Bugün sayfasındaki Takvim sekmesi bu sayfayı
// iframe'de açar. _AdminLayout <head>'deki küçük betik çerçeve içinde html.admin-embed ekler
// (menü ve üst çubuk gizlenir). Bu dosya yalnız o durumda çalışır:
//  - Başka bir sayfaya giden bağlantı ana pencerede açılır (rezervasyon detayı vb.); aynı sayfanın
//    ay/filtre değişiklikleri çerçevede kalır.
//  - Yatay parmak hareketi, dokunulan yerde yatay kaydırılabilir alan (takvim ızgarası) kenara
//    dayanmışsa ana sayfaya "sonraki/önceki sekme" olarak iletilir.
(function () {
    'use strict';
    if (!document.documentElement.classList.contains('admin-embed')) return;

    var parentWindow = window.parent;

    document.addEventListener('click', function (e) {
        if (e.defaultPrevented || e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey) return;
        var a = e.target.closest ? e.target.closest('a[href]') : null;
        if (!a || (a.target && a.target !== '_self') || a.hasAttribute('download') || a.hasAttribute('data-bs-toggle')) return;
        var href = a.getAttribute('href');
        if (!href || href.charAt(0) === '#' || /^(javascript|mailto|tel):/i.test(href)) return;
        var url = new URL(a.href, location.href);
        if (url.origin === location.origin && url.pathname.toLowerCase() === location.pathname.toLowerCase()) return;
        e.preventDefault();
        window.top.location.href = url.href;
    });

    function scrollableX(el, dir) {
        for (; el && el !== document.body && el !== document.documentElement; el = el.parentElement) {
            if (el.scrollWidth <= el.clientWidth + 1) continue;
            var ox = getComputedStyle(el).overflowX;
            if (ox !== 'auto' && ox !== 'scroll') continue;
            if (dir === 'next' && el.scrollLeft + el.clientWidth < el.scrollWidth - 1) return true;
            if (dir === 'prev' && el.scrollLeft > 1) return true;
        }
        return false;
    }

    var start = null;
    document.addEventListener('touchstart', function (e) {
        if (e.touches.length !== 1 || e.target.closest('input, select, textarea, .modal.show')) { start = null; return; }
        var t = e.touches[0];
        // Kenar durumu hareketin BAŞINDA ölçülür: ızgara bu harekette kenara kaydıysa sekme değişmez.
        start = { x: t.clientX, y: t.clientY, time: Date.now(), next: scrollableX(e.target, 'next'), prev: scrollableX(e.target, 'prev') };
    }, { passive: true });

    document.addEventListener('touchend', function (e) {
        if (!start || !e.changedTouches.length) return;
        var t = e.changedTouches[0];
        var dx = t.clientX - start.x, dy = t.clientY - start.y, s = start;
        start = null;
        if (Date.now() - s.time > 800 || Math.abs(dx) < 60 || Math.abs(dx) < Math.abs(dy) * 1.8) return;
        var dir = dx < 0 ? 'next' : 'prev';
        if (s[dir] || document.querySelector('.modal.show')) return;
        parentWindow.postMessage({ type: 'dash-swipe', dir: dir }, location.origin);
    }, { passive: true });
})();

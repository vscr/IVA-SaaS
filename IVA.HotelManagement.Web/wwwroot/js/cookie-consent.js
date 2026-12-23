// Çerez onayı (01.10.2026, KVKK): Google Analytics yalnız ziyaretçi "Kabul et" derse yüklenir.
// Tercih "cookie_consent" çerezinde (granted | denied) 180 gün durur. Altbilgideki
// [data-cookie-settings] düğmesi bandı yeniden açar; kabul geri alınırsa sayfa yenilenir (yüklenmiş
// ölçüm kodu sayfadan kaldırılamaz) ve GA çerezleri silinir.
(function () {
    'use strict';
    var banner = document.getElementById('cookieConsent');
    if (!banner) return;
    var gaId = banner.getAttribute('data-ga-id') || '';
    var NAME = 'cookie_consent';
    var MAX_AGE = 180 * 24 * 60 * 60;
    var loaded = false;

    function read() {
        var m = document.cookie.match(/(?:^|;\s*)cookie_consent=(granted|denied)(?:;|$)/);
        return m ? m[1] : null;
    }

    function write(value) {
        document.cookie = NAME + '=' + value + '; Max-Age=' + MAX_AGE + '; Path=/; SameSite=Lax' +
            (location.protocol === 'https:' ? '; Secure' : '');
    }

    function clearAnalyticsCookies() {
        document.cookie.split(';').forEach(function (part) {
            var name = part.split('=')[0].trim();
            if (name !== '_ga' && name.indexOf('_ga_') !== 0 && name !== '_gid') return;
            var host = location.hostname, domains = ['', host, '.' + host];
            var parts = host.split('.');
            if (parts.length > 2) domains.push('.' + parts.slice(-2).join('.'));
            domains.forEach(function (d) {
                document.cookie = name + '=; Max-Age=0; Path=/' + (d ? '; Domain=' + d : '');
            });
        });
    }

    function loadAnalytics() {
        if (loaded || !/^[A-Za-z0-9-]{4,40}$/.test(gaId)) return;
        loaded = true;
        window.dataLayer = window.dataLayer || [];
        window.gtag = function () { window.dataLayer.push(arguments); };
        window.gtag('js', new Date());
        window.gtag('config', gaId);
        var s = document.createElement('script');
        s.async = true;
        s.src = 'https://www.googletagmanager.com/gtag/js?id=' + encodeURIComponent(gaId);
        document.head.appendChild(s);
    }

    function show() {
        banner.hidden = false;
        var first = banner.querySelector('[data-cookie-choice="granted"]');
        if (first) first.focus({ preventScroll: true });
    }

    banner.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-cookie-choice]');
        if (!btn) return;
        var choice = btn.getAttribute('data-cookie-choice');
        write(choice);
        banner.hidden = true;
        if (choice === 'granted') loadAnalytics();
        else {
            clearAnalyticsCookies();
            if (loaded) location.reload();
        }
    });

    document.addEventListener('click', function (e) {
        if (e.target.closest('[data-cookie-settings]')) show();
    });

    var current = read();
    if (current === 'granted') loadAnalytics();
    else if (current === null) banner.hidden = false;
})();

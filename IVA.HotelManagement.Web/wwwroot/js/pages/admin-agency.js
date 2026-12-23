// Acenteler — /Admin/Agency (Acente A-a, 16.11.2026)
// Tek sayfa: onay bekleyen acente talepleri, acente listesi ve adresle açılan çekmece.
//
// - Çekmece adresle açılır (?id=12&tab=fiyat, ?new=1). Listeden açınca sayfa yenilenmez: aynı adres fetch edilir,
//   yalnız #agencyDrawer değiştirilir ve adres geçmişe eklenir (pushState). Geri tuşu (popstate) çekmeceyi kapatır;
//   Kapat düğmesi de bu kaydı geri alır. Sayfa doğrudan çekmeceli adresle açıldıysa Kapat adresi yerinde temizler.
// - Sekme ve rezervasyon listesi seçimi sunucuda çizilmiş bölümleri gösterir/gizler; adres replaceState ile güncellenir
//   (geçmişe kayıt eklenmez, böylece geri tuşu doğrudan çekmeceyi kapatır).
// - Kayıtlar partial-submit.js ile yapılır (data-partial-submit); 'partial:updated' sonrası adres çekmecenin data-url'ine
//   eşitlenir (ör. yeni acente → ?id=…&tab=fiyat), menü sayacı onay bölümündeki sayıya eşitlenir, liste süzgeci yeniden
//   uygulanır.
// - Ekstre dönemi formu (GET) çekmeceyi yerinde yeniler; Yazdır tarayıcının yazdırma görünümünü açar.
// - JS kapalıyken bütün bağlantı ve formlar adresle çalışır.
// Saf yardımcılar window.AdminAgency altında (node testi DOM olmadan yükler: IVA.HotelManagement.Tests/js/admin-agency.test.js).
(function () {
    'use strict';

    var BASE = '/Admin/Agency';
    var TABS = ['bilgi', 'fiyat', 'kullanici', 'rezervasyon', 'ekstre'];
    var LISTS = ['yaklasan', 'gecmis', 'iptal'];
    var DRAWER_KEYS = ['id', 'new', 'tab', 'liste', 'from', 'to'];

    function positive(value) {
        var n = parseInt(value || '', 10);
        return n > 0 ? n : null;
    }

    // Adresin çekmece durumu.
    function parse(search) {
        var p = new URLSearchParams(search || '');
        var id = positive(p.get('id'));
        return {
            id: id,
            isNew: id == null && p.get('new') === '1',
            tab: id != null && TABS.indexOf(p.get('tab')) >= 0 ? p.get('tab') : 'bilgi',
            list: LISTS.indexOf(p.get('liste')) >= 0 ? p.get('liste') : 'yaklasan',
            highlight: positive(p.get('highlight'))
        };
    }

    function isOpen(state) { return state.id != null || state.isNew; }

    // Tek parametreyi değiştirir; varsayılan değer adreste yazılmaz.
    function withParam(search, key, value, defaultValue) {
        var p = new URLSearchParams(search || '');
        if (value == null || value === '' || value === defaultValue) p.delete(key); else p.set(key, value);
        var s = p.toString();
        return s ? '?' + s : '';
    }

    // Çekmece kapanınca adresten çekmece parametreleri ve tek seferlik vurgu düşer.
    function withoutDrawer(search) {
        var p = new URLSearchParams(search || '');
        DRAWER_KEYS.concat(['highlight']).forEach(function (k) { p.delete(k); });
        var s = p.toString();
        return s ? '?' + s : '';
    }

    function normalize(text) { return String(text || '').toLocaleLowerCase('tr').trim(); }

    // Liste süzgeci: ad araması + Aktif / Pasif / Tümü.
    function matches(item, query, status) {
        if (status === 'aktif' && !item.active) return false;
        if (status === 'pasif' && item.active) return false;
        var q = normalize(query);
        return q === '' || normalize(item.name).indexOf(q) >= 0;
    }

    function badgeText(count) { return count > 99 ? '99+' : String(count); }

    // Çekmece geçmişi. env: { history, location, load(url) → Promise<bool>, hide() }.
    function createRouter(env) {
        var pushed = false;
        return {
            // Listeden açılış: önce içerik yüklenir, sonra adres geçmişe eklenir. false: çağıran tam sayfaya gider.
            open: function (url) {
                return env.load(url).then(function (ok) {
                    if (!ok) return false;
                    env.history.pushState({ agencyDrawer: true }, '', url);
                    pushed = true;
                    return true;
                });
            },
            // Kapat: bu sayfa açtıysa geçmiş kaydı geri alınır (popstate kapatır); değilse adres yerinde temizlenir.
            close: function () {
                if (pushed && env.history.state && env.history.state.agencyDrawer) {
                    env.history.back();
                    return 'back';
                }
                pushed = false;
                env.history.replaceState(null, '', BASE + withoutDrawer(env.location.search));
                env.hide();
                return 'replace';
            },
            // Geri/ileri: adres çekmecesizse kapanır, çekmeceliyse o çekmece yüklenir.
            popstate: function () {
                if (!isOpen(parse(env.location.search))) {
                    pushed = false;
                    env.hide();
                    return 'hide';
                }
                pushed = !!(env.history.state && env.history.state.agencyDrawer);
                env.load(env.location.pathname + env.location.search);
                return 'load';
            },
            // Sekme, liste, kayıt sonrası: geçmişe kayıt eklemeden adres güncellenir.
            replace: function (url) {
                env.history.replaceState(env.history.state, '', url);
            }
        };
    }

    window.AdminAgency = {
        parse: parse, isOpen: isOpen, withParam: withParam, withoutDrawer: withoutDrawer,
        normalize: normalize, matches: matches, badgeText: badgeText, createRouter: createRouter
    };

    if (typeof document === 'undefined' || !document.querySelector || !window.history || !window.fetch || !window.DOMParser) return;

    var lastOpener = null;

    function drawer() { return document.getElementById('agencyDrawer'); }

    function drawerOpen() { var d = drawer(); return !!d && !d.hidden; }

    function syncBody() { document.body.classList.toggle('agency-drawer-open', drawerOpen()); }

    function markSelected() {
        var d = drawer();
        var id = d && !d.hidden ? parse(new URL(d.getAttribute('data-url') || BASE, location.href).search).id : null;
        document.querySelectorAll('[data-agency-item]').forEach(function (row) {
            var selected = id != null && row.id === 'agency-' + id;
            row.classList.toggle('is-selected', selected);
            var link = row.querySelector('[data-agency-open]');
            if (link) { if (selected) link.setAttribute('aria-current', 'true'); else link.removeAttribute('aria-current'); }
        });
    }

    function focusDrawer() {
        var title = document.getElementById('agencyDrawerTitle');
        if (title) title.focus({ preventScroll: true });
    }

    function hide() {
        var d = drawer();
        if (!d) return;
        d.hidden = true;
        d.classList.remove('is-open');
        d.removeAttribute('data-agency-drawer');
        d.setAttribute('data-url', BASE);
        d.textContent = '';
        syncBody();
        markSelected();
        if (lastOpener && lastOpener.isConnected) lastOpener.focus({ preventScroll: true });
        lastOpener = null;
    }

    function load(url) {
        return fetch(url, { credentials: 'same-origin', cache: 'no-store', headers: { 'Accept': 'text/html' } })
            .then(function (response) {
                // Oturum düştüyse ya da sayfa başka yere yönlendirdiyse tam sayfaya gidilir.
                if (!response.ok) return false;
                var final = new URL(response.url || url, location.href);
                if (final.origin !== location.origin || final.pathname.toLowerCase() !== BASE.toLowerCase()) return false;
                return response.text().then(function (html) {
                    var doc = new DOMParser().parseFromString(html, 'text/html');
                    var fresh = doc.getElementById('agencyDrawer');
                    var current = drawer();
                    if (!fresh || !current) return false;
                    current.replaceWith(document.importNode(fresh, true));
                    syncBody();
                    markSelected();
                    if (drawerOpen()) focusDrawer();
                    return true;
                });
            })
            .catch(function () { return false; });
    }

    var router = createRouter({ history: window.history, location: window.location, load: load, hide: hide });

    function currentUrl() { return location.pathname + location.search; }

    function setDrawerUrl(url) {
        var d = drawer();
        if (d) d.setAttribute('data-url', url);
        router.replace(url);
    }

    function showTab(key) {
        var d = drawer();
        if (!d) return;
        d.querySelectorAll('[data-agency-panel]').forEach(function (panel) {
            panel.hidden = panel.getAttribute('data-agency-panel') !== key;
        });
        d.querySelectorAll('[data-agency-tab]').forEach(function (tab) {
            if (tab.getAttribute('data-agency-tab') === key) tab.setAttribute('aria-current', 'page');
            else tab.removeAttribute('aria-current');
        });
    }

    function showList(key) {
        var d = drawer();
        if (!d) return;
        d.querySelectorAll('[data-agency-list-panel]').forEach(function (panel) {
            panel.hidden = panel.getAttribute('data-agency-list-panel') !== key;
        });
        d.querySelectorAll('[data-agency-list]').forEach(function (button) {
            button.setAttribute('aria-pressed', button.getAttribute('data-agency-list') === key ? 'true' : 'false');
        });
    }

    function currentStatus() {
        var pressed = document.querySelector('[data-agency-status][aria-pressed="true"]');
        return pressed ? pressed.getAttribute('data-agency-status') : 'tumu';
    }

    function applyFilter() {
        var input = document.querySelector('[data-agency-search]');
        var query = input ? input.value : '';
        var status = currentStatus();
        var shown = 0;
        document.querySelectorAll('[data-agency-item]').forEach(function (row) {
            var visible = matches({ name: row.getAttribute('data-name'), active: row.getAttribute('data-active') === 'true' }, query, status);
            row.hidden = !visible;
            if (visible) shown++;
        });
        var none = document.querySelector('[data-agency-none]');
        if (none) none.hidden = shown > 0;
    }

    // Menüdeki "Acenteler" sayacı onay bölümündeki sayıya eşitlenir.
    function syncBadge() {
        var section = document.getElementById('agencyApprovals');
        if (!section) return;
        var count = parseInt(section.getAttribute('data-count') || '0', 10) || 0;
        var badge = document.querySelector('[data-menu-badge="Agencies"]');
        if (count === 0) { if (badge) badge.remove(); return; }
        if (!badge) {
            var link = document.querySelector('.sidebar-sublink[href="' + BASE + '"]');
            if (!link) return;
            badge = document.createElement('span');
            badge.className = 'sidebar-badge';
            badge.setAttribute('data-menu-badge', 'Agencies');
            link.appendChild(badge);
        }
        badge.textContent = badgeText(count);
        badge.setAttribute('aria-label', count + ' bekleyen');
    }

    function plainClick(event) {
        return event.button === 0 && !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey;
    }

    document.addEventListener('click', function (event) {
        var target = event.target instanceof Element ? event.target : null;
        if (!target) return;

        var opener = target.closest('a[data-agency-open]');
        if (opener && plainClick(event)) {
            event.preventDefault();
            lastOpener = opener;
            var href = opener.href;
            router.open(href).then(function (ok) { if (!ok) location.assign(href); });
            return;
        }

        var closer = target.closest('[data-agency-close]');
        if (closer && plainClick(event)) {
            event.preventDefault();
            router.close();
            return;
        }

        var tab = target.closest('a[data-agency-tab]');
        if (tab && plainClick(event)) {
            event.preventDefault();
            showTab(tab.getAttribute('data-agency-tab'));
            setDrawerUrl(new URL(tab.href).pathname + new URL(tab.href).search);
            return;
        }

        var list = target.closest('a[data-agency-list]');
        if (list && plainClick(event)) {
            event.preventDefault();
            showList(list.getAttribute('data-agency-list'));
            setDrawerUrl(new URL(list.href).pathname + new URL(list.href).search);
            return;
        }

        var status = target.closest('button[data-agency-status]');
        if (status) {
            event.preventDefault();
            document.querySelectorAll('[data-agency-status]').forEach(function (b) {
                b.setAttribute('aria-pressed', b === status ? 'true' : 'false');
            });
            applyFilter();
            return;
        }

        if (target.closest('[data-agency-print]')) {
            event.preventDefault();
            window.print();
        }
    });

    document.addEventListener('input', function (event) {
        if (event.target instanceof Element && event.target.matches('[data-agency-search]')) applyFilter();
    });

    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement)) return;
        if (form.hasAttribute('data-agency-filter')) {
            event.preventDefault();
            applyFilter();
            return;
        }
        if (form.hasAttribute('data-agency-get')) {
            event.preventDefault();
            var url = BASE + '?' + new URLSearchParams(new FormData(form)).toString();
            load(url).then(function (ok) { if (ok) router.replace(url); else location.assign(url); });
        }
    });

    window.addEventListener('popstate', function () { router.popstate(); });

    document.addEventListener('keydown', function (event) {
        if (event.key !== 'Escape' || !drawerOpen()) return;
        if (document.querySelector('dialog[open], .modal.show')) return; // önce onay penceresi kapanır
        event.preventDefault();
        router.close();
    });

    document.addEventListener('partial:updated', function () {
        var d = drawer();
        var url = d ? d.getAttribute('data-url') : null;
        if (url && url !== currentUrl()) router.replace(url);
        syncBody();
        markSelected();
        syncBadge();
        applyFilter();
    });

    // İlk açılış.
    syncBody();
    if (drawerOpen()) focusDrawer();
    var highlighted = document.querySelector('[data-agency-highlight]');
    if (highlighted) highlighted.scrollIntoView({ block: 'center' });
})();

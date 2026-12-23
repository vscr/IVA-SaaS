// Rezervasyon listesi (/Admin/ReservationManagement) — Heritage admin-reservations.js (T3b).
// Sıralama ve sayfalama tam sayfa yenilemiyor: #reservation-list-container içeriği AJAX ile
// _ReservationListPartial'dan yeniden çekilir; scroll ve filtreler korunur.
// SaaS farkı: durum/iptal formları Heritage'daki AJAX + PanelDialog/ReservationCancel penceresi yerine normal
// POST ile gönderilir (onay: data-confirm); sunucu Referer'e (filtreli listeye) döner.
(function () {
    'use strict';

    var container = document.getElementById('reservation-list-container');
    if (!container) return;

    function loadList(url, pushState) {
        container.setAttribute('aria-busy', 'true');
        return fetch(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (res) {
                if (!res.ok) throw new Error('HTTP ' + res.status);
                return res.text();
            })
            .then(function (html) {
                container.innerHTML = html;
                container.removeAttribute('aria-busy');
                restoreOpen();
                if (pushState !== false) {
                    history.pushState({ reservationListUrl: url }, '', url);
                }
                syncSort(url);
                syncNewReservationLink();
            })
            .catch(function () {
                // AJAX başarısız olursa normal gezinmeye düş.
                window.location.href = url;
            });
    }

    // Sıralama AJAX ile değişince liste dışındaki adresler (filtre formu, hızlı çipler, seçili filtre
    // etiketleri, Excel) de yeni sıralamayı taşısın; yoksa sonraki filtre eski sıralamaya döner.
    function syncSort(url) {
        var params = new URL(url, window.location.href).searchParams;
        var sortBy = params.get('SortBy'), sortDir = params.get('SortDir');
        if (!sortBy || !sortDir) return;
        var form = document.getElementById('resFilterForm');
        if (form) {
            if (form.elements.SortBy) form.elements.SortBy.value = sortBy;
            if (form.elements.SortDir) form.elements.SortDir.value = sortDir;
        }
        document.querySelectorAll('.res-filters a[href*="SortBy="], [data-export-link]').forEach(function (a) {
            var u = new URL(a.getAttribute('href'), window.location.href);
            u.searchParams.set('SortBy', sortBy);
            u.searchParams.set('SortDir', sortDir);
            a.setAttribute('href', u.pathname + u.search);
        });
    }

    // Üst çubuktaki "Yeni Rezervasyon" kayıttan sonra bu listeye (filtre, sıralama, sayfa) döner; adres AJAX ile
    // değişince dönüş adresi de güncellenir (sunucu yalnız yerel adresi kabul eder).
    function syncNewReservationLink() {
        document.querySelectorAll('a[data-new-reservation]').forEach(function (a) {
            var u = new URL(a.getAttribute('href'), window.location.href);
            u.searchParams.set('returnUrl', window.location.pathname + window.location.search);
            a.setAttribute('href', u.pathname + u.search);
        });
    }

    // Sıralama + sayfalama bağlantıları (olay devri: içerik değişse de çalışır)
    container.addEventListener('click', function (e) {
        var link = e.target.closest('a.sort-link, a.page-link');
        if (!link || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
        e.preventDefault();
        loadList(link.getAttribute('href'));
    });

    // Satır altı detay — ok düğmesi ya da satırın boş bir yerine tıklama açar/kapatır
    // (bağlantı, düğme, form ve menüler kendi işini yapar).
    function setDetail(row, open) {
        var button = row.querySelector('[data-res-expand]');
        var detail = button && document.getElementById(button.getAttribute('aria-controls'));
        if (!detail) return false;
        button.setAttribute('aria-expanded', open ? 'true' : 'false');
        button.setAttribute('title', open ? 'Detayları gizle' : 'Detayları göster');
        row.classList.toggle('is-expanded', open);
        detail.hidden = !open;
        return true;
    }

    // Açık satırlar tam yenilemede (F5, kaydedip listeye dönüş) geri açılır. keep-place.js yalnız details/collapse
    // kimliklerini saklar; bu satırlar özel düğmeyle açıldığı için kendi listesini tutar (sekme başına, 30 dakika).
    var openKey = 'iva:res-open:' + window.location.pathname;
    function readOpen() {
        try {
            var value = JSON.parse(sessionStorage.getItem(openKey) || 'null');
            if (!value || !Array.isArray(value.ids) || !(Date.now() - value.at < 30 * 60 * 1000)) return [];
            return value.ids.filter(function (id) { return typeof id === 'string' && /^[0-9]{1,12}$/.test(id); }).slice(0, 200);
        } catch (e) { return []; }
    }
    function saveOpen() {
        var ids = [];
        container.querySelectorAll('tr[data-res-row].is-expanded').forEach(function (row) { ids.push(row.getAttribute('data-res-row')); });
        try {
            if (ids.length) sessionStorage.setItem(openKey, JSON.stringify({ at: Date.now(), ids: ids }));
            else sessionStorage.removeItem(openKey);
        } catch (e) { /* depolama kapalı */ }
    }
    function restoreOpen() {
        readOpen().forEach(function (id) {
            var row = container.querySelector('tr[data-res-row="' + id + '"]');
            if (row && !row.classList.contains('is-expanded')) setDetail(row, true);
        });
    }

    function toggleDetail(row) {
        var button = row.querySelector('[data-res-expand]');
        if (!button) return;
        if (setDetail(row, button.getAttribute('aria-expanded') !== 'true')) saveOpen();
    }

    restoreOpen();

    container.addEventListener('click', function (e) {
        var button = e.target.closest('[data-res-expand]');
        var row = e.target.closest('tr[data-res-row]');
        if (!row) return;
        if (!button && e.target.closest('a, button, form, input, select, label, .dropdown-menu')) return;
        if (!button && window.getSelection && String(window.getSelection()).length > 0) return; // metin seçerken kapanmasın
        toggleDetail(row);
    });

    // Mobil sıralama seçimi
    container.addEventListener('change', function (e) {
        if (e.target && e.target.id === 'mobile-sort-select' && e.target.value) {
            loadList(e.target.value);
        }
    });

    // Tarayıcı geri/ileri: AJAX ile değiştirilen adrese dönülünce listeyi yenile
    window.addEventListener('popstate', function () {
        loadList(window.location.href, false);
    });

    // Filtre formu: boş alanlar adrese yazılmasın (okunur adres; sayfa numarası zaten taşınmaz).
    var filterForm = document.getElementById('resFilterForm');
    if (filterForm) {
        filterForm.addEventListener('submit', function () {
            Array.prototype.forEach.call(filterForm.elements, function (el) {
                if (el.name && !el.disabled && (el.value === '' || el.value == null)) el.disabled = true;
            });
            // Geri ile dönülürse alanlar kullanılabilir kalsın
            setTimeout(function () {
                Array.prototype.forEach.call(filterForm.elements, function (el) { el.disabled = false; });
            }, 0);
        });
    }
})();

// iCal Takvim Senkronizasyonu ekranı — /Admin/Calendar/IcalSettings
// 24.09.2026: 14 odalı kurulumda sayfa 42 alanla tek seferde açılıyordu. Odalar katlanır
// hale getirildi, arama ve "sadece bağlı odalar" filtresi eklendi.
//
// ⚠️ ÖNEMLİ: Filtre ve katlama YALNIZCA GÖRÜNÜMÜ etkiler. Hiçbir oda DOM'dan çıkarılmaz.
// Sunucu tarafı (CalendarController.UpdateIcalUrls) form'da gelmeyen her oda+platform
// toggle'ını "false" yazar; gizlenen bir oda DOM'dan çıksaydı o odanın ayarları sessizce
// kapanırdı. Bu yüzden gizleme sadece CSS ile (is-hidden) yapılır.

(function () {
    'use strict';

    var STATE_KEY = 'ivapms.ical.openRooms';

    // ===== KATLAMA DURUMUNU HATIRLA =====
    function readOpenRooms() {
        try {
            var raw = localStorage.getItem(STATE_KEY);
            return raw ? JSON.parse(raw) : [];
        } catch (e) {
            return [];
        }
    }

    function writeOpenRooms(codes) {
        try {
            localStorage.setItem(STATE_KEY, JSON.stringify(codes));
        } catch (e) {
            /* localStorage kapalı olabilir — ekran yine çalışır */
        }
    }

    function currentOpenRooms() {
        return Array.prototype.map.call(
            document.querySelectorAll('.ical-room-panel.show'),
            function (el) { return el.dataset.roomCode; });
    }

    // ===== URL ALANI OTOMATİK BÜYÜME =====
    function autoGrow(el) {
        el.style.height = 'auto';
        el.style.height = el.scrollHeight + 'px';
    }

    function growAll(root) {
        (root || document).querySelectorAll('textarea.auto-grow-url').forEach(autoGrow);
    }

    // ===== FİLTRE =====
    function applyFilter() {
        var searchBox = document.getElementById('icalSearch');
        var onlyConnected = document.getElementById('icalOnlyConnected');
        var term = searchBox ? searchBox.value.trim().toLocaleLowerCase('tr') : '';
        var connectedOnly = onlyConnected ? onlyConnected.checked : false;
        var visible = 0;

        document.querySelectorAll('.ical-room-card').forEach(function (card) {
            var haystack = (card.dataset.search || '');
            var matchesTerm = term === '' || haystack.indexOf(term) !== -1;
            var matchesConnected = !connectedOnly || card.dataset.connected === 'true';
            var show = matchesTerm && matchesConnected;

            card.classList.toggle('is-hidden', !show);
            if (show) visible++;
        });

        var empty = document.getElementById('icalFilterEmpty');
        if (empty) empty.style.display = visible === 0 ? 'block' : 'none';

        var counter = document.getElementById('icalVisibleCount');
        if (counter) counter.textContent = visible;
    }

    // ===== TOPLU AÇ / KAPAT =====
    function setAll(open) {
        document.querySelectorAll('.ical-room-card:not(.is-hidden) .ical-room-panel').forEach(function (panel) {
            var instance = bootstrap.Collapse.getOrCreateInstance(panel, { toggle: false });
            if (open) instance.show(); else instance.hide();
        });
    }

    // ===== DIŞA AKTARMA URL'İ KOPYALA =====
    function copyExportUrl(roomCode) {
        var input = document.getElementById('exportUrl_' + roomCode);
        var icon = document.getElementById('clipIcon_' + roomCode);
        if (!input || !navigator.clipboard) return;

        navigator.clipboard.writeText(input.value).then(function () {
            if (!icon) return;
            icon.className = 'bi bi-check text-success';
            setTimeout(function () { icon.className = 'bi bi-clipboard'; }, 2000);
        });
    }

    document.addEventListener('DOMContentLoaded', function () {
        // Platform toggle'ı — sadece görsel geri bildirim. URL alanı disabled yapılmaz,
        // kapalıyken bile URL girilip kaydedilebilir (senkronda kullanılmaz).
        document.querySelectorAll('.platform-toggle').forEach(function (toggle) {
            toggle.addEventListener('change', function () {
                var box = document.getElementById(this.dataset.target);
                if (box) box.classList.toggle('platform-off', !this.checked);
                refreshChips(this.closest('.ical-room-card'));
            });
        });

        // Başlıktaki rozetler kart kapalıyken de doğru görünsün
        function refreshChips(card) {
            if (!card) return;
            card.querySelectorAll('.platform-toggle').forEach(function (toggle) {
                var chip = card.querySelector('.ical-chip[data-platform="' + toggle.dataset.platform + '"]');
                if (!chip || chip.classList.contains('none')) return;
                chip.classList.toggle('on', toggle.checked);
                chip.classList.toggle('off', !toggle.checked);
            });
        }

        // Katlanan panel ilk açıldığında textarea yüksekliği hesaplanabilir hale gelir
        // (gizliyken scrollHeight 0 döner).
        document.querySelectorAll('.ical-room-panel').forEach(function (panel) {
            panel.addEventListener('shown.bs.collapse', function () {
                growAll(panel);
                writeOpenRooms(currentOpenRooms());
            });
            panel.addEventListener('hidden.bs.collapse', function () {
                writeOpenRooms(currentOpenRooms());
            });
        });

        // Sayfa yüklenince en son açık bırakılan odaları geri aç
        var remembered = readOpenRooms();
        remembered.forEach(function (code) {
            var panel = document.querySelector('.ical-room-panel[data-room-code="' + code + '"]');
            if (panel) bootstrap.Collapse.getOrCreateInstance(panel, { toggle: false }).show();
        });

        var searchBox = document.getElementById('icalSearch');
        if (searchBox) searchBox.addEventListener('input', applyFilter);

        var onlyConnected = document.getElementById('icalOnlyConnected');
        if (onlyConnected) onlyConnected.addEventListener('change', applyFilter);

        var expandAll = document.getElementById('icalExpandAll');
        if (expandAll) expandAll.addEventListener('click', function () { setAll(true); });

        var collapseAll = document.getElementById('icalCollapseAll');
        if (collapseAll) collapseAll.addEventListener('click', function () { setAll(false); });

        document.querySelectorAll('[data-copy-room]').forEach(function (btn) {
            btn.addEventListener('click', function () { copyExportUrl(this.dataset.copyRoom); });
        });

        growAll(document);
        applyFilter();
    });
})();

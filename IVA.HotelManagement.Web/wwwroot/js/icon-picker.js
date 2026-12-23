// ===== HOTEL MANAGEMENT — İKON SEÇİCİ (06.07.2026) =====
// Admin/FeatureCatalog Create/Edit sayfalarında kullanılan zengin, kategorize,
// tıkla-seç ikon seçici. Bootstrap Icons v1.11.3 (proje genelinde zaten kullanılan
// aynı ikon seti) içinden, otel/oda özellik ve olanaklarıyla alakalı ~150 ikon
// kategorilere ayrılarak sunuluyor. Serbest metin girişi de korunuyor —
// kataloğa girmeyen nadir bir ikon gerekirse elle yazılabiliyor.
(function () {
    'use strict';

    var ICON_CATALOG = {
        "Genel": ["star", "star-fill", "heart", "heart-fill", "check-circle", "check-circle-fill",
            "award", "trophy", "gem", "tag", "tags", "bookmark", "bookmark-fill", "flag", "flag-fill"],

        "Ev / Oda": ["house", "house-fill", "house-door", "house-door-fill", "house-heart",
            "door-open", "door-closed", "window", "stairs", "key", "key-fill", "lock", "lock-fill",
            "unlock", "layers", "grid-3x3", "box", "box-seam", "buildings", "buildings-fill", "building"],

        "Konfor / İklim": ["snow", "snow2", "snow3", "thermometer", "thermometer-half",
            "thermometer-sun", "thermometer-snow", "wind", "droplet", "droplet-half", "droplet-fill",
            "sun", "sun-fill", "sunrise", "sunset", "moon-stars", "moon-stars-fill", "cloud", "cloud-sun",
            "brightness-high", "brightness-low"],

        "Mutfak / Yeme-İçme": ["cup-hot", "cup-hot-fill", "cup", "cup-fill", "cup-straw",
            "egg-fried", "egg", "basket", "basket2", "basket3", "cart", "cart-fill"],

        "Banyo / Temizlik": ["droplet-half", "stars", "brush"],

        "Eğlence / Teknoloji": ["tv", "tv-fill", "wifi", "wifi-1", "wifi-2", "laptop", "pc-display",
            "keyboard", "printer", "printer-fill", "volume-up", "volume-up-fill", "music-note",
            "music-note-beamed", "speaker", "speaker-fill", "controller", "dice-5", "dice-6",
            "camera", "camera-fill", "camera-video", "camera-video-fill", "phone", "telephone",
            "telephone-fill", "headset"],

        "Dış Mekan / Manzara": ["tree", "tree-fill", "flower1", "flower2", "flower3", "water",
            "binoculars", "binoculars-fill", "geo-alt", "geo-alt-fill", "compass", "map", "pin-map",
            "signpost", "signpost-2", "signpost-split"],

        "Ulaşım": ["car-front", "car-front-fill", "bicycle", "airplane", "airplane-fill", "truck",
            "fuel-pump", "fuel-pump-fill", "ev-station", "ev-station-fill"],

        "Güvenlik": ["shield", "shield-check", "shield-lock", "shield-fill-check", "bell", "bell-fill",
            "exclamation-triangle", "exclamation-triangle-fill", "bandaid", "bandaid-fill", "heart-pulse"],

        "Erişilebilirlik / Aile": ["person", "person-fill", "people", "people-fill",
            "person-wheelchair", "person-hearts", "universal-access"],

        "Elektrik / Enerji": ["lightning", "lightning-fill", "lightning-charge", "lightning-charge-fill",
            "battery", "battery-charging", "battery-full", "plug", "plug-fill", "lightbulb", "lightbulb-fill"],

        "İş / Ofis": ["briefcase", "briefcase-fill", "envelope", "envelope-fill", "chat", "chat-fill", "chat-dots"],

        "Etkinlik / Hediye": ["gift", "gift-fill", "balloon", "balloon-fill", "balloon-heart", "cake2"],

        "Zaman / Rezervasyon": ["clock", "clock-fill", "alarm", "alarm-fill", "stopwatch",
            "calendar", "calendar-check", "calendar-event", "calendar2-week"]
    };

    function injectStyles() {
        if (document.getElementById('iconPickerStyles')) return;
        var style = document.createElement('style');
        style.id = 'iconPickerStyles';
        style.textContent =
            '.icon-picker-category{font-size:0.72rem;font-weight:700;color:#999;text-transform:uppercase;' +
            'letter-spacing:0.03em;margin:0.9rem 0 0.4rem;}' +
            '.icon-picker-category:first-child{margin-top:0;}' +
            '.icon-picker-row{display:flex;flex-wrap:wrap;gap:0.4rem;}' +
            '.icon-picker-btn{width:42px;height:42px;display:flex;align-items:center;justify-content:center;' +
            'border:1px solid #e5e5e5;border-radius:8px;background:#fff;font-size:1.15rem;color:#333;' +
            'cursor:pointer;transition:all 0.12s;}' +
            '.icon-picker-btn:hover{border-color:#1B2A4A;color:#1B2A4A;background:#f8f9fa;transform:scale(1.08);}' +
            '.icon-picker-btn.active{background:#1B2A4A;border-color:#1B2A4A;color:#fff;}';
        document.head.appendChild(style);
    }

    function initIconPicker() {
        var input = document.getElementById('iconClassInput');
        var preview = document.getElementById('iconPreview');
        var trigger = document.getElementById('iconPickerTrigger');
        if (!input || !preview || !trigger) return;

        injectStyles();

        // ===== Modal DOM'unu bir kere oluştur =====
        var modalHtml =
            '<div class="modal fade" id="iconPickerModal" tabindex="-1">' +
            '  <div class="modal-dialog modal-lg modal-dialog-scrollable">' +
            '    <div class="modal-content">' +
            '      <div class="modal-header">' +
            '        <h5 class="modal-title"><i class="bi bi-grid-3x3-gap me-2"></i>İkon Seç</h5>' +
            '        <button type="button" class="btn-close" data-bs-dismiss="modal"></button>' +
            '      </div>' +
            '      <div class="modal-body">' +
            '        <div class="input-group input-group-sm mb-3">' +
            '          <span class="input-group-text bg-white border-end-0"><i class="bi bi-search text-muted"></i></span>' +
            '          <input type="text" id="iconPickerSearch" class="form-control border-start-0" placeholder="İkon ara... (örn: wifi, güneş, araç)" />' +
            '        </div>' +
            '        <div id="iconPickerGrid"></div>' +
            '        <p id="iconPickerNoResult" class="text-muted text-center py-3" style="display:none; font-size:0.85rem;">' +
            '          <i class="bi bi-emoji-frown me-1"></i>Eşleşen ikon bulunamadı. Aşağıdaki alandan elle yazabilirsin.' +
            '        </p>' +
            '      </div>' +
            '    </div>' +
            '  </div>' +
            '</div>';
        document.body.insertAdjacentHTML('beforeend', modalHtml);

        var modalEl = document.getElementById('iconPickerModal');
        var modal = new bootstrap.Modal(modalEl);
        var grid = document.getElementById('iconPickerGrid');
        var searchInput = document.getElementById('iconPickerSearch');
        var noResult = document.getElementById('iconPickerNoResult');

        function currentIconName() {
            // "bi bi-wifi" -> "wifi"
            var val = (input.value || '').trim();
            var match = val.match(/bi-([a-z0-9-]+)/i);
            return match ? match[1] : '';
        }

        function selectIcon(name) {
            input.value = 'bi bi-' + name;
            preview.className = 'bi bi-' + name + ' fs-5';
            modal.hide();
        }

        function renderGrid(filterText) {
            var q = (filterText || '').trim().toLowerCase();
            var selected = currentIconName();
            var html = '';
            var anyMatch = false;

            Object.keys(ICON_CATALOG).forEach(function (category) {
                var icons = ICON_CATALOG[category].filter(function (name) {
                    return q === '' || name.toLowerCase().indexOf(q) !== -1;
                });
                if (icons.length === 0) return;
                anyMatch = true;

                html += '<div class="icon-picker-category">' + category + '</div>';
                html += '<div class="icon-picker-row">';
                icons.forEach(function (name) {
                    var isActive = name === selected;
                    html += '<button type="button" class="icon-picker-btn' + (isActive ? ' active' : '') +
                        '" data-icon="' + name + '" title="' + name + '">' +
                        '<i class="bi bi-' + name + '"></i>' +
                        '</button>';
                });
                html += '</div>';
            });

            grid.innerHTML = html;
            noResult.style.display = anyMatch ? 'none' : 'block';

            grid.querySelectorAll('.icon-picker-btn').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    selectIcon(btn.dataset.icon);
                });
            });
        }

        trigger.addEventListener('click', function () {
            searchInput.value = '';
            renderGrid('');
            modal.show();
            setTimeout(function () { searchInput.focus(); }, 300);
        });

        searchInput.addEventListener('input', function () {
            renderGrid(searchInput.value);
        });

        // Kullanıcı input'a elle yazarsa da önizleme canlı güncellensin
        // (önceden bu, her sayfada ayrı ayrı tekrarlanan küçük bir inline
        // script'ti — 06.07.2026'da buraya, tek bir yere taşındı).
        input.addEventListener('input', function () {
            preview.className = (input.value || 'bi bi-question-circle') + ' fs-5';
        });
    }

    document.addEventListener('DOMContentLoaded', initIconPicker);
})();

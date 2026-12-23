// ===== Çocuk yaş seçici (03.10.2026, yol haritası 3.2 / K4) =====
// Klasik + Wizard rezervasyon ekranı ve panel/acente/takvim formları her çocuk için bir yaş seçici kullanır.
// Seçiciler name="ChildAges" (tekrarlayan anahtar) ile formla gider; ücreti yalnız sunucu hesaplar (ChildPolicy).
// cfg: { maxAge, ageLabel ("{0}. çocuğun yaşı"), agePlaceholder, ageOption ("{0} yaş") } — ChildPolicyText.ClientConfig.
(function () {
    'use strict';

    function fmt(s, v) { return String(s || '').replace('{0}', v); }

    function syncName(select, name) {
        if (select.value === '') select.removeAttribute('name'); else select.name = name;
    }

    // Mevcut seçimleri koruyarak count kadar seçici çizer. values: başlangıç yaşları (dizi, isteğe bağlı).
    function render(container, count, cfg, values, onChange, options) {
        if (!container || !cfg) return;
        options = options || {};
        var previous = read(container, true);
        var start = previous.length ? previous : (values || []);
        container.innerHTML = '';
        container.hidden = count <= 0;
        for (var i = 0; i < count; i++) {
            var wrap = document.createElement('div');
            wrap.className = options.wrapClass || 'child-age-field';
            var id = (container.id || 'childAges') + '_' + i;
            var label = document.createElement('label');
            label.className = options.labelClass || 'form-label small mb-1';
            label.htmlFor = id;
            label.textContent = fmt(cfg.ageLabel, i + 1);
            var select = document.createElement('select');
            select.id = id;
            select.className = options.selectClass || 'form-select form-select-sm';
            select.required = options.required !== false;
            select.setAttribute('data-child-age', '');
            var empty = document.createElement('option');
            empty.value = '';
            empty.textContent = cfg.agePlaceholder || '';
            select.appendChild(empty);
            for (var a = 0; a <= cfg.maxAge; a++) {
                var opt = document.createElement('option');
                opt.value = String(a);
                opt.textContent = fmt(cfg.ageOption, a);
                select.appendChild(opt);
            }
            var v = start[i];
            if (v !== undefined && v !== null && v !== '' && +v >= 0 && +v <= cfg.maxAge) select.value = String(v);
            // Seçilmemiş seçici formla gitmez (boş değer sayı alanına bağlanamaz); sunucu eksik yaşı ayrıca bildirir.
            syncName(select, options.name || 'ChildAges');
            select.addEventListener('change', function (e) { syncName(e.target, options.name || 'ChildAges'); });
            if (onChange) select.addEventListener('change', onChange);
            wrap.appendChild(label);
            wrap.appendChild(select);
            container.appendChild(wrap);
        }
    }

    // Seçili yaşlar. Eksik seçim varsa null (partial=true ise seçilmeyenler '' olarak döner).
    function read(container, partial) {
        if (!container) return partial ? [] : [];
        var selects = container.querySelectorAll('select[data-child-age]');
        var ages = [];
        for (var i = 0; i < selects.length; i++) {
            var v = selects[i].value;
            if (v === '') {
                if (!partial) return null;
                ages.push('');
            } else {
                ages.push(parseInt(v, 10));
            }
        }
        return ages;
    }

    window.ChildAges = { render: render, read: read };
})();

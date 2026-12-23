// İlk kurulum sihirbazı, 2. adım: "Her birim ayrı" / "Aynı özellikte birden çok oda" seçimi.
// İki bölüm de formda durur; seçili olmayan gizlenir, içindekiler kaybolmaz. Kaydedilen yalnız seçili bölümdür.
(function () {
    'use strict';
    var form = document.getElementById('setup-rooms');
    if (!form) return;
    var warning = document.getElementById('setup-mode-warning');
    var radios = form.querySelectorAll('input[name="Mode"]');

    function section(mode) { return form.querySelector('[data-mode-section="' + mode + '"]'); }
    function currentMode() {
        var checked = form.querySelector('input[name="Mode"]:checked');
        return checked ? checked.value : 'types';
    }

    // Sayfa açıldığından beri değişmiş alan var mı?
    function isDirty(container) {
        if (!container) return false;
        var fields = container.querySelectorAll('input, textarea, select');
        for (var i = 0; i < fields.length; i++) {
            var f = fields[i];
            if (f.type === 'hidden') continue;
            if (f.type === 'checkbox' || f.type === 'radio') { if (f.checked !== f.defaultChecked) return true; }
            else if (f.value !== f.defaultValue) return true;
        }
        return false;
    }

    function apply(previous) {
        var mode = currentMode();
        form.setAttribute('data-mode', mode);
        // Gizli bölümde geçici olarak kapatılmış alanlar geri açılır.
        form.querySelectorAll('[data-setup-disabled]').forEach(function (f) {
            f.disabled = false;
            f.removeAttribute('data-setup-disabled');
        });
        if (warning) warning.hidden = !(previous && previous !== mode && isDirty(section(previous)));
    }

    var last = currentMode();
    radios.forEach(function (radio) {
        radio.addEventListener('change', function () {
            apply(last);
            last = currentMode();
        });
    });

    // Gizli bölümdeki geçersiz bir alan (ör. sınır dışı sayı) tarayıcının form denetimini sessizce durdurmasın:
    // gönderimden hemen önce o alanlar kapatılır (sunucu zaten yalnız seçili bölümü kaydeder).
    form.addEventListener('click', function (event) {
        var button = event.target.closest('button[type="submit"]');
        if (!button) return;
        var hidden = section(currentMode() === 'units' ? 'types' : 'units');
        if (!hidden) return;
        hidden.querySelectorAll('input, textarea, select').forEach(function (f) {
            if (!f.disabled && f.willValidate && !f.checkValidity()) {
                f.disabled = true;
                f.setAttribute('data-setup-disabled', 'true');
            }
        });
    }, true);

    form.classList.add('js-ready');
    apply(null);

    // "Birim ekle" / "N birim oluştur" sonrası sayfa başa dönmesin: eklenen ilk birime gidilir.
    var added = form.querySelector('[data-mode-section="units"] [autofocus]');
    if (added) {
        added.scrollIntoView({ block: 'center' });
        try { added.focus({ preventScroll: true }); } catch (e) { added.focus(); }
    }
})();

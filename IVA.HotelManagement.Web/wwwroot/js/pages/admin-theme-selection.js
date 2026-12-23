// ===== PMS — Panel Tema ekranı: kayıtlı seçim ile formdaki seçim (15.11.2026) =====
// Saf yardımcılar (DOM yok). admin-sitesettings-panel.js bunlarla "Şu an kullanılan" kartını, takım kartlarının
// rozetlerini ve "Değişiklik kaydedilmedi" çubuğunu yönetir; node --test IVA.HotelManagement.Tests/js/admin-theme-selection.test.js
// aynı işlevleri tarayıcısız dener.
(function (root) {
    'use strict';

    // Formun kaydedilen alanları (SiteSettingsController.UpdateTheme). themeId formda değişmez, izlenmez.
    var FIELDS = ['paletteId', 'colorPrimary', 'colorAccent', 'colorBg', 'colorSurface', 'colorText', 'colorMuted',
        'colorBorder', 'fontHeading', 'fontBody', 'btnRadius', 'cardRadius', 'themeMode'];

    // Kart rozetleri: kayıtlı ve formda seçili "Kullanılıyor"; yalnız formda seçili "Seçildi — kaydedilmedi";
    // yalnız kayıtlı (başka kart seçildi) "Şu an kullanılan". Görünüm sınıfı karttaki data-state'tir.
    var BADGES = {
        'in-use': 'Kullanılıyor',
        'pending': 'Seçildi — kaydedilmedi',
        'previous': 'Şu an kullanılan'
    };
    var BADGE_ICONS = {
        'in-use': 'bi-check-circle-fill',
        'pending': 'bi-pencil-fill',
        'previous': 'bi-check2'
    };

    // Karşılaştırma için değer: renkler büyük harf #RRGGBB, köşe "Npx", geri kalanı kırpılmış metin.
    function normalize(name, value) {
        var v = value == null ? '' : String(value).trim();
        if (name.indexOf('color') === 0) return v.toUpperCase();
        if (name === 'btnRadius' || name === 'cardRadius') {
            var n = parseInt(v, 10);
            return isNaN(n) ? v : n + 'px';
        }
        return v;
    }

    // Kayıtlı değerden farklı alanların adları (sıra FIELDS'teki gibi).
    function changedFields(saved, current) {
        var out = [];
        FIELDS.forEach(function (name) {
            if (normalize(name, saved && saved[name]) !== normalize(name, current && current[name])) out.push(name);
        });
        return out;
    }

    function isDirty(saved, current) {
        return changedFields(saved, current).length > 0;
    }

    function cardState(paletteId, savedId, currentId) {
        var inUse = !!savedId && paletteId === savedId;
        var picked = !!currentId && paletteId === currentId;
        if (inUse && picked) return 'in-use';
        if (picked) return 'pending';
        if (inUse) return 'previous';
        return '';
    }

    function badgeText(state) {
        return BADGES[state] || '';
    }

    function badgeIcon(state) {
        return BADGE_ICONS[state] || '';
    }

    // Süzgeç seçili kartı gizliyorsa "Tümü"ne dönülür; görünüyorsa süzgeç olduğu gibi kalır.
    function visibleFilter(activeFilter, cardGroup) {
        return !activeFilter || activeFilter === 'all' || activeFilter === cardGroup ? (activeFilter || 'all') : 'all';
    }

    // Vazgeç: forma yazılacak kayıtlı değerler (alan adı → değer). Köşeler kaydırıcı için sayı olarak da verilir.
    function restorePlan(saved) {
        var values = {};
        FIELDS.forEach(function (name) { values[name] = normalize(name, saved && saved[name]); });
        return {
            values: values,
            btnRadiusNumber: parseInt(values.btnRadius, 10) || 0,
            cardRadiusNumber: parseInt(values.cardRadius, 10) || 0
        };
    }

    var api = {
        FIELDS: FIELDS,
        BADGES: BADGES,
        normalize: normalize,
        changedFields: changedFields,
        isDirty: isDirty,
        cardState: cardState,
        badgeText: badgeText,
        badgeIcon: badgeIcon,
        visibleFilter: visibleFilter,
        restorePlan: restorePlan
    };
    root.IvaThemeSelection = api;
    if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof window !== 'undefined' ? window : this);

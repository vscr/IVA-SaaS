// ===== Tema kontrast hesabı (JS kopyası) =====
// Core/Helpers/ThemeContrast.cs ile aynı formül (WCAG 2.2, sRGB bağıl parlaklık). Eşitlik paylaşılan örnek
// tablosuyla sabit: IVA.HotelManagement.Tests/js/theme-contrast-samples.json (xUnit: ThemeCatalogTests,
// Node: IVA.HotelManagement.Tests/js/theme-contrast.test.js).
(function (root) {
    'use strict';

    var WHITE = '#FFFFFF';
    var INK = '#141414';
    var MINIMUM = 4.5;

    function rgb(hex) {
        var h = String(hex || '').trim();
        if (/^#[0-9A-Fa-f]{3}$/.test(h)) h = '#' + h[1] + h[1] + h[2] + h[2] + h[3] + h[3];
        if (!/^#[0-9A-Fa-f]{6}$/.test(h)) return null;
        return [parseInt(h.substr(1, 2), 16), parseInt(h.substr(3, 2), 16), parseInt(h.substr(5, 2), 16)];
    }

    function channel(c) {
        var s = c / 255;
        return s <= 0.04045 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
    }

    function luminance(hex) {
        var c = rgb(hex);
        if (!c) return NaN;
        return 0.2126 * channel(c[0]) + 0.7152 * channel(c[1]) + 0.0722 * channel(c[2]);
    }

    function ratio(a, b) {
        var la = luminance(a), lb = luminance(b);
        return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
    }

    function inkFor(background) {
        return ratio(WHITE, background) >= ratio(INK, background) ? WHITE : INK;
    }

    var api = { WHITE: WHITE, INK: INK, MINIMUM: MINIMUM, luminance: luminance, ratio: ratio, inkFor: inkFor };
    if (typeof module !== 'undefined' && module.exports) module.exports = api;
    else root.IvaThemeContrast = api;
})(this);

// ===== Panel Tema ekranı: canlı önizleme (15.11.2026) =====
// Formdaki (kaydedilmemiş) değerler, panelin içindeki aynı kaynaklı iframe'de açılan gerçek misafir sitesine uygulanır.
// Sunucuya hiçbir şey gitmez, hiçbir şey saklanmaz. Değişken bloğu Web/Services/ThemeMarkup.Variables ile birebir aynı
// metindir (sırası ve biçimi dahil); eşitlik ortak örnek tablosuyla sabit: IVA.HotelManagement.Tests/js/theme-preview-samples.json
// (xUnit: ThemePreviewSamplesTests, Node: IVA.HotelManagement.Tests/js/theme-preview.test.js). Otomatik düğme yazısı
// theme-contrast.js'ten (C# ThemeContrast'ın kopyası).
(function (root) {
    'use strict';

    var contrast = root.IvaThemeContrast
        || (typeof require === 'function' ? require('./theme-contrast.js') : null);

    // ThemeContrast.Normalize: #RGB açılır, büyük harf; geçersizse null.
    function normalizeColor(value) {
        var v = String(value == null ? '' : value).trim();
        if (/^#[0-9A-Fa-f]{3}$/.test(v)) v = '#' + v[1] + v[1] + v[2] + v[2] + v[3] + v[3];
        return /^#[0-9A-Fa-f]{6}$/.test(v) ? v.toUpperCase() : null;
    }

    // ThemeSettings.Px: tam sayı + "px" (beyaz liste 0–50; dışı geçersiz).
    function px(value) {
        var m = /^\s*(\d{1,3})\s*(px)?\s*$/i.exec(String(value == null ? '' : value));
        if (!m) return null;
        var n = parseInt(m[1], 10);
        return n <= 50 ? n + 'px' : null;
    }

    // ThemeSettings.AccentTextOnDark: koyu paletin accentOnDark'ı yalnız otel kendi vurgusunu değiştirmediyse.
    function accentTextOnDark(dark, defaultAccent, accent) {
        return dark.accentOnDark && String(accent).toUpperCase() === String(defaultAccent || '').toUpperCase()
            ? dark.accentOnDark
            : accent;
    }

    // Form değerleri → değişkenler. values: { primary, accent, bg, surface, text, muted, border, fontHeading, fontBody,
    // btnRadius, cardRadius, mode }; dark: takımın (takım yoksa temanın) koyu paleti; defaultAccent: o paletin açık vurgusu.
    // Bir değer geçersizse (ör. yazılmakta olan renk) null döner; önizleme son geçerli hâlinde kalır.
    function variables(values, dark, defaultAccent) {
        var names = ['primary', 'accent', 'bg', 'surface', 'text', 'muted', 'border'];
        var c = {};
        for (var i = 0; i < names.length; i++) {
            c[names[i]] = normalizeColor(values[names[i]]);
            if (!c[names[i]]) return null;
        }
        var btn = px(values.btnRadius), card = px(values.cardRadius);
        if (!btn || !card || !values.fontHeading || !values.fontBody || !dark) return null;
        return {
            mode: values.mode === 'dark' ? 'dark' : 'light',
            fontsUrl: fontsUrl(values.fontHeading, values.fontBody),
            light: [
                ['--iva-primary', c.primary],
                ['--iva-accent', c.accent],
                ['--iva-bg', c.bg],
                ['--iva-surface', c.surface],
                ['--iva-text', c.text],
                ['--iva-text-muted', c.muted],
                ['--iva-border', c.border],
                ['--iva-primary-ink', contrast.inkFor(c.primary)],
                ['--iva-accent-ink', contrast.inkFor(c.accent)],
                ['--iva-accent-text', c.accent],
                ['--iva-font-heading', "'" + values.fontHeading + "', Georgia, serif"],
                ['--iva-font-body', "'" + values.fontBody + "', system-ui, sans-serif"],
                ['--iva-btn-radius', btn],
                ['--iva-card-radius', card]
            ],
            dark: [
                ['color-scheme', 'dark'],
                ['--iva-bg', dark.bg],
                ['--iva-surface', dark.surface],
                ['--iva-text', dark.text],
                ['--iva-text-muted', dark.muted],
                ['--iva-border', dark.border],
                ['--iva-dark-deep', dark.deep],
                ['--iva-dark-field', dark.field],
                ['--iva-accent-text', accentTextOnDark(dark, defaultAccent, c.accent)]
            ]
        };
    }

    // ThemeMarkup.Variables ile aynı metin.
    function cssText(vars) {
        function block(list) {
            return list.map(function (p) { return '    ' + p[0] + ': ' + p[1] + ';\n'; }).join('');
        }
        return ':root {\n' + block(vars.light) + '}\n:root[data-mode="dark"] {\n' + block(vars.dark) + '}';
    }

    // ThemeSettings.GoogleFontsUrl ile aynı adres (Uri.EscapeDataString = encodeURIComponent, yazı tipi adlarında).
    function fontsUrl(heading, body) {
        var families = heading === body ? [heading] : [heading, body];
        return 'https://fonts.googleapis.com/css2?'
            + families.map(function (f) { return 'family=' + encodeURIComponent(f) + ':wght@300;400;500;600;700'; }).join('&')
            + '&display=swap';
    }

    // Değişkenleri bir misafir sitesi belgesine uygular (iframe). Sayfada tema bloğu yoksa (hata, başka sayfa) false.
    // darkCssHref: koyu modun yapısal kuralları (theme-dark.css); sunucu yalnız koyu modda bağlar, burada açılır/kapanır.
    function apply(doc, vars, darkCssHref) {
        var style = doc && doc.getElementById('iva-theme');
        if (!style || !vars) return false;
        var css = cssText(vars);
        if (style.textContent !== css) style.textContent = css;
        doc.documentElement.setAttribute('data-mode', vars.mode);

        var fonts = doc.querySelector('link[href^="https://fonts.googleapis.com/css2"]');
        if (!fonts) {
            fonts = doc.createElement('link');
            fonts.rel = 'stylesheet';
            doc.head.appendChild(fonts);
        }
        if (fonts.getAttribute('href') !== vars.fontsUrl) fonts.setAttribute('href', vars.fontsUrl);

        var darkLinks = Array.prototype.slice.call(doc.querySelectorAll('link[rel="stylesheet"]'))
            .filter(function (l) { return (l.getAttribute('href') || '').indexOf('/css/theme-dark.css') !== -1; });
        if (vars.mode === 'dark' && darkLinks.length === 0 && darkCssHref) {
            var link = doc.createElement('link');
            link.rel = 'stylesheet';
            link.href = darkCssHref;
            doc.head.appendChild(link);
        }
        darkLinks.forEach(function (l) { l.disabled = vars.mode !== 'dark'; });
        return true;
    }

    // Kutu ölçüsü: masaüstü 1280 px küçültülerek kutuya sığar; telefon 390 px gerçek boyutta (kutu darsa küçülür).
    function frameLayout(device, boxWidth, boxHeight) {
        var width = device === 'phone' ? 390 : 1280;
        var scale = boxWidth > 0 ? Math.min(1, boxWidth / width) : 1;
        return {
            width: width,
            height: Math.round(boxHeight / scale),
            scale: scale,
            offset: Math.max(0, Math.round((boxWidth - width * scale) / 2))
        };
    }

    // Odak tuzağı: Tab son öğedeyse ilke, Shift+Tab ilk öğedeyse sona döner; odak pencere dışındaysa ilk (geri: son)
    // öğeye gelir. -1: tarayıcının olağan sırası yeterli.
    function trapIndex(count, index, backwards) {
        if (count <= 0) return -1;
        if (index < 0) return backwards ? count - 1 : 0;
        if (backwards && index === 0) return count - 1;
        if (!backwards && index === count - 1) return 0;
        return -1;
    }

    // Büyük önizleme penceresi: aynı önizleme kutusu (iframe dahil) pencereye taşınır, kapanınca eski yerine döner ve
    // odak açan düğmeye geri verilir. o: { dialog, slot, box, opener, onToggle(open) }. DOM'a yalnız bu nesneler
    // üzerinden dokunur (Node testinde sahte nesnelerle denenir).
    function largePreview(o) {
        var isOpen = false, home = null, next = null;

        function show() {
            if (isOpen) return false;
            isOpen = true;
            home = o.box.parentNode;
            next = o.box.nextSibling;
            o.slot.appendChild(o.box);
            if (typeof o.dialog.showModal === 'function') o.dialog.showModal();
            else o.dialog.setAttribute('open', '');
            if (o.onToggle) o.onToggle(true);
            return true;
        }

        function hide() {
            if (!isOpen) return false;
            isOpen = false;
            if (home) home.insertBefore(o.box, next && next.parentNode === home ? next : null);
            if (typeof o.dialog.close === 'function') { if (o.dialog.open) o.dialog.close(); }
            else o.dialog.removeAttribute('open');
            if (o.onToggle) o.onToggle(false);
            if (o.opener && typeof o.opener.focus === 'function') o.opener.focus();
            return true;
        }

        // Esc kapatır; Tab/Shift+Tab pencerede döner. focusables: penceredeki odaklanabilir öğeler (sırasıyla).
        function keydown(e, focusables, active) {
            if (!isOpen) return false;
            if (e.key === 'Escape') {
                e.preventDefault();
                hide();
                return true;
            }
            if (e.key !== 'Tab') return false;
            var target = trapIndex(focusables.length, focusables.indexOf(active), !!e.shiftKey);
            if (target < 0) return false;
            e.preventDefault();
            focusables[target].focus();
            return true;
        }

        return { show: show, hide: hide, keydown: keydown, isOpen: function () { return isOpen; } };
    }

    var api = {
        trapIndex: trapIndex,
        largePreview: largePreview,
        normalizeColor: normalizeColor,
        px: px,
        accentTextOnDark: accentTextOnDark,
        variables: variables,
        cssText: cssText,
        fontsUrl: fontsUrl,
        apply: apply,
        frameLayout: frameLayout
    };
    root.IvaThemePreview = api;
    if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof window !== 'undefined' ? window : this);

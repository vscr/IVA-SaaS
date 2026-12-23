// ===== PMS — Admin/SiteSettings/Index sayfa scripti =====
(function () {
    'use strict';

    // ── Tab yönetimi ──
    document.querySelectorAll('.nav-tabs .nav-link[data-tab]').forEach(link => {
        link.addEventListener('click', function (e) {
            e.preventDefault();
            const tab = this.dataset.tab;

            // Nav aktif
            document.querySelectorAll('.nav-tabs .nav-link[data-tab]').forEach(l => l.classList.remove('active'));
            this.classList.add('active');

            // Panel göster/gizle
            document.querySelectorAll('.tab-pane[id^="tab-"]').forEach(p => p.style.display = 'none');
            document.getElementById('tab-' + tab).style.display = 'block';

            // URL'e tab parametresi ekle (back/reload için)
            const url = new URL(window.location);
            url.searchParams.set('tab', tab);
            window.history.replaceState({}, '', url);
        });
    });

    // ── Sayfa yüklenince URL'deki tab'ı aktif et ──
    document.addEventListener('DOMContentLoaded', function () {
        const urlTab = new URLSearchParams(window.location.search).get('tab');
        if (urlTab) {
            const link = Array.from(document.querySelectorAll('.nav-tabs .nav-link[data-tab]')).find(item => item.dataset.tab === urlTab);
            if (link) link.click();
        }

        // Font önizlemeleri
        const headingSelect = document.querySelector('select[name="fontHeading"]');
        const bodySelect = document.querySelector('select[name="fontBody"]');
        if (headingSelect) updateFontPreview(headingSelect, 'previewHeading');
        if (bodySelect) updateFontPreview(bodySelect, 'previewBody');
        updatePreview();
    });

    // ── Renk takımları ve koyu paletler: tek kaynak ThemeCatalog (form üzerindeki data-theme-json) ──
    // docs/THEME_PALETTES.md §2, §6: takım seçimi 7 rengi ve modu doldurur; koyu palet seçili takımdan, takım yoksa temadan.
    const THEME = (function () {
        try { return JSON.parse(document.getElementById('themeForm')?.dataset.themeJson || '{}'); }
        catch (e) { return {}; }
    })();
    const PALETTES = THEME.palettes || {};
    const THEME_DARK = THEME.themeDark || null;

    function currentDark() {
        const id = document.getElementById('hiddenPaletteId')?.value;
        return (id && PALETTES[id] && PALETTES[id].dark) || THEME_DARK;
    }

    // Düğme yazısı sitedeki gibi otomatik: beyaz ile koyu mürekkepten kontrastı yüksek olan (theme-contrast.js).
    function inkFor(color) {
        return window.IvaThemeContrast ? window.IvaThemeContrast.inkFor(color) : '#fff';
    }

    // Elle renk, font ya da köşe değişikliği takımı bırakmaz: seçili kart işaretli kalır, koyu palet takımdan gelir.
    function selectPalette(card) {
        const id = card.dataset.palette;
        const p = PALETTES[id];
        if (!p) return;
        document.querySelectorAll('.palette-card').forEach(c => c.setAttribute('aria-pressed', c === card ? 'true' : 'false'));
        const hidden = document.getElementById('hiddenPaletteId');
        if (hidden) hidden.value = id;
        setColor('pickerPrimary', 'txtPrimary', p.primary);
        setColor('pickerAccent', 'txtAccent', p.accent);
        setColor('pickerBg', 'txtBg', p.bg);
        setColor('pickerSurface', 'txtSurface', p.surface);
        setColor('pickerText', 'txtText', p.text);
        setColor('pickerMuted', 'txtMuted', p.muted);
        setColor('pickerBorder', 'txtBorder', p.border);
        // Koyu takım koyu, açık takım açık modla açılır; otel modu sonra değiştirebilir.
        const mode = document.getElementById(p.mode === 'dark' ? 'modeDark' : 'modeLight');
        if (mode) mode.checked = true;
        const detail = document.getElementById('paletteDetail');
        if (detail) detail.textContent = p.detail || '';
        updatePreview();
        refreshThemeState();
    }

    function filterPalettes(chip) {
        const group = chip.dataset.paletteFilter;
        document.querySelectorAll('.palette-chip').forEach(c => c.setAttribute('aria-pressed', c === chip ? 'true' : 'false'));
        document.querySelectorAll('.palette-group').forEach(g => {
            g.hidden = group !== 'all' && g.dataset.paletteGroup !== group;
        });
    }

    document.querySelectorAll('.palette-card').forEach(card => card.addEventListener('click', () => selectPalette(card)));
    document.querySelectorAll('.palette-chip').forEach(chip => chip.addEventListener('click', () => filterPalettes(chip)));

    // Kart görünür olsun: süzgeç gizliyorsa "Tümü"ne dönülür; telefonda gruplar yatay şerittir, kart kendi şeridinde
    // görünür. focus: "Kartı göster" düğmesi sayfayı da karta kaydırır ve odağı karta verir. İlk açılışta sayfa
    // kaydırılmaz (üstteki "Şu an kullanılan" kartı görünür kalır).
    function revealCard(id, focus) {
        const card = id ? document.querySelector('.palette-card[data-palette="' + CSS.escape(id) + '"]') : null;
        if (!card) return;
        const group = card.closest('.palette-group')?.dataset.paletteGroup;
        const active = document.querySelector('.palette-chip[aria-pressed="true"]')?.dataset.paletteFilter;
        const wanted = SEL ? SEL.visibleFilter(active, group) : 'all';
        if (wanted !== active) {
            const chip = document.querySelector('.palette-chip[data-palette-filter="' + wanted + '"]');
            if (chip) filterPalettes(chip);
        }
        const strip = card.closest('.palette-strip');
        // .palette-strip konumlandırılmış kaptır: kartın offsetLeft'i şeride göredir.
        if (strip && strip.scrollWidth > strip.clientWidth) strip.scrollLeft = card.offsetLeft - 8;
        if (focus) {
            card.scrollIntoView({ block: 'center', inline: 'nearest' });
            card.focus({ preventScroll: true });
        }
    }

    document.addEventListener('DOMContentLoaded', function () {
        revealCard(document.querySelector('.palette-card[aria-pressed="true"]')?.dataset.palette, false);
    });

    // ── Kayıtlı seçim ile formdaki seçim (admin-theme-selection.js) ──
    // Kayıtlı değerler "Şu an kullanılan" kartının data-theme-saved'inden okunur; kayıttan sonra kısmi gönderim o kartı
    // yeniler ve buradaki karşılaştırma yeni kayıtlı değerlere göre yapılır.
    const SEL = window.IvaThemeSelection;
    const themeForm = document.getElementById('themeForm');
    let themeSaved = readThemeSaved();
    let themeSubmitting = false;

    function readThemeSaved() {
        try { return JSON.parse(document.getElementById('themeInUse')?.dataset.themeSaved || 'null'); }
        catch (e) { return null; }
    }

    function readThemeForm() {
        const data = new FormData(themeForm);
        const out = {};
        SEL.FIELDS.forEach(name => { out[name] = data.get(name) ?? ''; });
        return out;
    }

    function themeDirty() {
        return !!(SEL && themeForm && themeSaved) && SEL.isDirty(themeSaved, readThemeForm());
    }

    function refreshThemeState() {
        if (!SEL || !themeForm || !themeSaved) return;
        const current = readThemeForm();
        document.querySelectorAll('.palette-card').forEach(card => {
            const state = SEL.cardState(card.dataset.palette, themeSaved.paletteId, current.paletteId);
            card.dataset.state = state;
            const text = document.getElementById('palette-badge-' + card.dataset.palette);
            if (text) {
                text.textContent = SEL.badgeText(state);
                const icon = text.previousElementSibling;
                if (icon) icon.className = 'bi ' + SEL.badgeIcon(state);
            }
        });
        const dirty = SEL.isDirty(themeSaved, current);
        document.getElementById('themeSaveBar')?.classList.toggle('is-dirty', dirty);
        const note = document.getElementById('themeSaveBarNote');
        if (note) note.textContent = dirty ? 'Değişiklik kaydedilmedi' : '';
        const revert = document.getElementById('themeRevert');
        if (revert) revert.hidden = !dirty;
    }

    // Vazgeç: formdaki bütün tema alanları kayıtlı değerlere döner (takım, 7 renk, yazı tipleri, köşeler, mod).
    function revertTheme() {
        if (!SEL || !themeSaved) return;
        const plan = SEL.restorePlan(themeSaved);
        const v = plan.values;
        const hidden = document.getElementById('hiddenPaletteId');
        if (hidden) hidden.value = v.paletteId;
        document.querySelectorAll('.palette-card').forEach(c => c.setAttribute('aria-pressed', c.dataset.palette === v.paletteId ? 'true' : 'false'));
        const detail = document.getElementById('paletteDetail');
        if (detail) detail.textContent = (v.paletteId && PALETTES[v.paletteId]?.detail) || detail.dataset.empty || '';
        setColor('pickerPrimary', 'txtPrimary', v.colorPrimary);
        setColor('pickerAccent', 'txtAccent', v.colorAccent);
        setColor('pickerBg', 'txtBg', v.colorBg);
        setColor('pickerSurface', 'txtSurface', v.colorSurface);
        setColor('pickerText', 'txtText', v.colorText);
        setColor('pickerMuted', 'txtMuted', v.colorMuted);
        setColor('pickerBorder', 'txtBorder', v.colorBorder);
        const heading = document.getElementById('selFontHeading');
        if (heading) { heading.value = v.fontHeading; updateFontPreview(heading, 'previewHeading'); }
        const body = document.getElementById('selFontBody');
        if (body) { body.value = v.fontBody; updateFontPreview(body, 'previewBody'); }
        const btnRange = document.getElementById('rangeBtnRadius');
        if (btnRange) { btnRange.value = plan.btnRadiusNumber; updateRadius(btnRange, 'lblBtnRadius', 'previewBtn', 'hiddenBtnRadius'); }
        const cardRange = document.getElementById('rangeCardRadius');
        if (cardRange) { cardRange.value = plan.cardRadiusNumber; updateRadius(cardRange, 'lblCardRadius', 'previewCard', 'hiddenCardRadius'); }
        const mode = document.getElementById(v.themeMode === 'dark' ? 'modeDark' : 'modeLight');
        if (mode) mode.checked = true;
        updatePreview();
        refreshThemeState();
        revealCard(v.paletteId, false);
        window.Toast?.info('Kaydedilmemiş tema değişiklikleri geri alındı.');
    }

    if (themeForm && SEL) {
        // Satır içi oninput/onchange işleyicileri önce çalışır (hedefte); form dinleyicisi kabarcıkta sonra.
        themeForm.addEventListener('input', () => { themeSubmitting = false; refreshThemeState(); });
        themeForm.addEventListener('change', () => { themeSubmitting = false; refreshThemeState(); });
        themeForm.addEventListener('submit', () => { themeSubmitting = true; });
        document.getElementById('themeRevert')?.addEventListener('click', revertTheme);
        // Kayıt sonucu (kısmi gönderim): yenilenen "Şu an kullanılan" kartından yeni kayıtlı değerler.
        document.addEventListener('partial:updated', e => {
            if (e.detail?.form !== themeForm) return;
            themeSubmitting = false;
            themeSaved = readThemeSaved() || themeSaved;
            refreshThemeState();
        });
        // Panelde ortak "kaydedilmemiş değişiklik" düzeneği yok; yalnız bu form için tarayıcı uyarısı.
        window.addEventListener('beforeunload', e => {
            if (themeSubmitting || !themeDirty()) return;
            e.preventDefault();
            e.returnValue = '';
        });
        document.addEventListener('DOMContentLoaded', refreshThemeState);
    }

    // "Kartı göster" (Şu an kullanılan kartı; kısmi kayıttan sonra yenilendiği için belge üzerinden dinlenir).
    document.addEventListener('click', e => {
        const button = e.target.closest?.('[data-theme-show-card]');
        if (button) revealCard(button.dataset.themeShowCard, true);
    });

    function setColor(pickerId, txtId, value) {
        const picker = document.getElementById(pickerId);
        const txt = document.getElementById(txtId);
        if (picker) picker.value = value;
        if (txt) txt.value = value;
    }

    function syncPickerToText(picker, txtId) {
        document.getElementById(txtId).value = picker.value;
        updatePreview();
    }

    function syncTextToPicker(txt, pickerId) {
        const val = txt.value.trim();
        if (/^#[0-9A-Fa-f]{6}$/.test(val)) {
            document.getElementById(pickerId).value = val;
            updatePreview();
        }
    }

    function updateRadius(rangeEl, lblId, previewId, hiddenId) {
        const val = rangeEl.value + 'px';
        document.getElementById(lblId).textContent = 'Şu an: ' + val;
        document.getElementById(previewId).style.borderRadius = val;
        document.getElementById(hiddenId).value = val;
        updatePreview();
    }

    function updateFontPreview(selectEl, previewId) {
        const fontName = selectEl.value;
        const preview = document.getElementById(previewId);
        if (!preview) return;
        const linkId = 'gf-' + fontName.replace(/\s+/g, '-');
        if (!document.getElementById(linkId)) {
            const link = document.createElement('link');
            link.id = linkId; link.rel = 'stylesheet';
            link.href = 'https://fonts.googleapis.com/css2?family=' + encodeURIComponent(fontName) + ':wght@400;600;700&display=swap';
            document.head.appendChild(link);
        }
        preview.style.fontFamily = "'" + fontName + "', serif";
        updatePreview();
    }

    function updatePreview() {
        const primary = document.getElementById('txtPrimary')?.value;
        const accent = document.getElementById('txtAccent')?.value;
        const border = document.getElementById('txtBorder')?.value;
        const btnR = document.getElementById('hiddenBtnRadius')?.value;
        const headingFont = document.querySelector('select[name="fontHeading"]')?.value;
        if (!primary) return;

        // Dark mod kontrolü
        const isDark = document.getElementById('modeDark')?.checked;

        // Koyu modda zemin, yüzey ve metin takımın (takım yoksa temanın) koyu paletinden, sitedeki gibi; açık modda formdaki değerler.
        const DARK = currentDark();
        const dark = isDark && DARK;
        const bg = dark ? DARK.bg : document.getElementById('txtBg')?.value;
        const text = dark ? DARK.text : document.getElementById('txtText')?.value;
        const previewBorder = dark ? DARK.border : border;

        // Canlı önizleme (iframe) kısa bir gecikmeyle yenilenir.
        scheduleLivePreview();

        // Telefondaki küçük önizleme kartı (themePreviewDock): aynı renkler, başlık yazı tipi ve düğme köşesi.
        const dock = document.getElementById('themePreviewDock');
        if (dock) {
            dock.style.background = dark ? DARK.surface : bg;
            dock.style.borderColor = previewBorder;
            const dp = document.getElementById('dockPrimary');
            if (dp) dp.style.background = primary;
            const da = document.getElementById('dockAccent');
            if (da) da.style.background = accent;
            const dh = document.getElementById('dockHeading');
            if (dh) { dh.style.color = text; dh.style.fontFamily = "'" + headingFont + "',serif"; }
            const db = document.getElementById('dockBtn');
            if (db) { db.style.background = primary; db.style.color = inkFor(primary); db.style.borderRadius = btnR; }
        }

        // Kaydırıcı düğme önizlemesi
        const pb = document.getElementById('previewBtn');
        if (pb) { pb.style.background = primary; pb.style.color = inkFor(primary); }
    }

    // ── Canlı önizleme: gerçek misafir sitesi aynı kaynaklı iframe'de (theme-preview.js) ──
    // Formdaki kaydedilmemiş değerler yalnız iframe belgesine uygulanır (tema bloğu, data-mode, yazı tipi bağlantısı,
    // koyu modun yapısal stili). Sunucuya hiçbir şey gitmez; sayfa her yüklendiğinde ve her form değişikliğinde
    // (100 ms gecikmeyle) yeniden uygulanır.
    const PREVIEW = window.IvaThemePreview;
    const live = document.getElementById('themeLive');
    const liveFrame = document.getElementById('themeLiveFrame');
    const liveViewport = document.getElementById('themeLiveViewport');
    const liveWide = window.matchMedia('(min-width: 992px)');
    let liveDevice = liveWide.matches ? 'desktop' : 'phone';
    let liveTimer = 0;
    let liveRequested = false;

    // Koyu paletin ait olduğu vurgu (ResolvedTheme.DefaultAccent): seçili takımın, takım yoksa temanın açık vurgusu.
    function currentDefaultAccent() {
        const id = document.getElementById('hiddenPaletteId')?.value;
        return (id && PALETTES[id] && PALETTES[id].accent) || THEME.themeAccent || '';
    }

    function liveValues() {
        const v = id => document.getElementById(id)?.value;
        return {
            primary: v('txtPrimary'), accent: v('txtAccent'), bg: v('txtBg'), surface: v('txtSurface'),
            text: v('txtText'), muted: v('txtMuted'), border: v('txtBorder'),
            fontHeading: v('selFontHeading'), fontBody: v('selFontBody'),
            btnRadius: v('hiddenBtnRadius'), cardRadius: v('hiddenCardRadius'),
            mode: document.getElementById('modeDark')?.checked ? 'dark' : 'light'
        };
    }

    // Yalnız aynı kaynaklı belge; iframe başka bir siteye gittiyse erişim hatası yakalanır.
    function frameDocument() {
        try {
            const doc = liveFrame?.contentDocument;
            if (!doc || liveFrame.contentWindow.location.origin !== location.origin) return null;
            return doc;
        } catch (e) {
            return null;
        }
    }

    function applyLivePreview() {
        liveTimer = 0;
        const doc = frameDocument();
        if (!doc || !PREVIEW) return false;
        const vars = PREVIEW.variables(liveValues(), currentDark(), currentDefaultAccent());
        // Geçersiz değer (ör. yazılmakta olan renk): önizleme son geçerli hâlinde kalır.
        if (!vars) return !!doc.getElementById('iva-theme');
        return PREVIEW.apply(doc, vars, live.dataset.darkCss);
    }

    function scheduleLivePreview() {
        if (!liveFrame || !liveRequested) return;
        clearTimeout(liveTimer);
        liveTimer = setTimeout(applyLivePreview, 100);
    }

    function liveStatus(state, message) {
        const status = document.getElementById('themeLiveStatus');
        if (status) status.hidden = state !== 'loading';
        const error = document.getElementById('themeLiveError');
        if (error) error.hidden = state !== 'error';
        const text = document.getElementById('themeLiveErrorText');
        if (text && message) text.textContent = message;
        liveFrame?.classList.toggle('is-ready', state === 'ready');
    }

    function loadLive() {
        if (!liveFrame) return;
        liveRequested = true;
        liveStatus('loading');
        const page = document.getElementById('themeLivePage')?.value || '/';
        const external = document.getElementById('themeLiveExternal');
        if (external) external.href = page;
        liveFrame.src = page;
    }

    function layoutLive() {
        if (!liveFrame || !liveViewport || !PREVIEW) return;
        const l = PREVIEW.frameLayout(liveDevice, liveViewport.clientWidth, liveViewport.clientHeight);
        liveFrame.style.width = l.width + 'px';
        liveFrame.style.height = l.height + 'px';
        liveFrame.style.transform = 'scale(' + l.scale + ')';
        liveFrame.style.insetInlineStart = l.offset + 'px';
    }

    function setLiveDevice(device) {
        liveDevice = device;
        document.querySelectorAll('.theme-live-device').forEach(b => b.setAttribute('aria-pressed', b.dataset.device === device ? 'true' : 'false'));
        layoutLive();
    }

    // Telefon ve tablette kutu kapalı başlar; site yalnız kutu görünürken yüklenir.
    function ensureLiveLoaded() {
        const visible = liveWide.matches || live?.classList.contains('is-open') || !!largeCtl?.isOpen();
        if (live?.dataset.siteOpen === 'true' && !liveRequested && visible) loadLive();
    }

    if (live) {
        liveFrame?.addEventListener('load', () => {
            if (!liveRequested) return;
            const doc = frameDocument();
            if (!doc) {
                liveStatus('error', 'Bu sayfa önizlenemedi: önizleme yalnız kendi sitenizin sayfalarında çalışır.');
                return;
            }
            if (doc.URL === 'about:blank') return;
            if (/^\/Hazirlaniyor/i.test(liveFrame.contentWindow.location.pathname)) {
                liveStatus('error', 'Siteniz henüz yayında değil; önizleme site yayına açılınca burada görünür.');
                return;
            }
            clearTimeout(liveTimer);
            if (applyLivePreview()) liveStatus('ready');
            else liveStatus('error', 'Bu sayfa önizlenemedi.');
        });
        document.querySelectorAll('.theme-live-device').forEach(b => b.addEventListener('click', () => setLiveDevice(b.dataset.device)));
        document.getElementById('themeLivePage')?.addEventListener('change', loadLive);
        const opener = document.getElementById('themeLiveOpen');
        opener?.addEventListener('click', () => {
            const open = !live.classList.contains('is-open');
            live.classList.toggle('is-open', open);
            opener.setAttribute('aria-expanded', open ? 'true' : 'false');
            const label = opener.querySelector('span');
            if (label) label.textContent = open ? 'Önizlemeyi kapat' : 'Önizlemeyi aç';
            if (open) {
                ensureLiveLoaded();
                layoutLive();
                live.scrollIntoView({ block: 'nearest' });
            }
        });
        liveWide.addEventListener?.('change', () => { ensureLiveLoaded(); layoutLive(); });
        if ('ResizeObserver' in window && liveViewport) new ResizeObserver(layoutLive).observe(liveViewport);
        document.addEventListener('DOMContentLoaded', () => {
            setLiveDevice(liveDevice);
            ensureLiveLoaded();
        });
    }

    // ── Büyük önizleme (theme-preview.js largePreview) ──
    // Aynı kutu ve iframe pencereye taşınır (taşınan iframe yeniden yüklenir, load dinleyicisi değerleri yeniden uygular).
    // Şeritteki denetimler formdaki asıl alanları değiştirir; form, kayıt çubuğu ve beforeunload aynı kalır.
    const large = document.getElementById('themeLarge');
    const largeOpener = document.getElementById('themeLargeOpen');
    const largeCtl = large && live && PREVIEW ? PREVIEW.largePreview({
        dialog: large,
        slot: document.getElementById('themeLargeSlot'),
        box: live,
        opener: largeOpener,
        onToggle: open => {
            document.documentElement.classList.toggle('theme-large-open', open);
            if (liveRequested) liveStatus('loading');
            if (open) {
                syncLargeControls();
                ensureLiveLoaded();
            }
            layoutLive();
        }
    }) : null;

    function syncLargeControls() {
        const palette = document.getElementById('themeLargePalette');
        if (palette) palette.value = document.getElementById('hiddenPaletteId')?.value || '';
        const heading = document.getElementById('themeLargeFontHeading');
        if (heading) heading.value = document.getElementById('selFontHeading')?.value || '';
        const body = document.getElementById('themeLargeFontBody');
        if (body) body.value = document.getElementById('selFontBody')?.value || '';
        const dark = !!document.getElementById('modeDark')?.checked;
        document.querySelectorAll('.theme-large-mode').forEach(b =>
            b.setAttribute('aria-pressed', (b.dataset.largeMode === 'dark') === dark ? 'true' : 'false'));
    }

    function largeFont(sourceId, targetId, previewId) {
        const source = document.getElementById(sourceId);
        const target = document.getElementById(targetId);
        if (!source || !target) return;
        target.value = source.value;
        updateFontPreview(target, previewId);
        refreshThemeState();
    }

    if (largeCtl) {
        largeOpener?.addEventListener('click', () => largeCtl.show());
        document.getElementById('themeLargeClose')?.addEventListener('click', () => largeCtl.hide());
        const focusables = () => [...large.querySelectorAll('button:not([disabled]), select:not([disabled]), a[href], iframe')]
            .filter(el => el.offsetParent !== null || el === document.activeElement);
        large.addEventListener('keydown', e => largeCtl.keydown(e, focusables(), document.activeElement));
        // Tarayıcının kendi Esc kapatması: kutu yine yerine döner.
        large.addEventListener('cancel', e => { e.preventDefault(); largeCtl.hide(); });
        large.addEventListener('close', () => largeCtl.hide());
        document.getElementById('themeLargePalette')?.addEventListener('change', e => {
            const card = document.querySelector('.palette-card[data-palette="' + CSS.escape(e.target.value) + '"]');
            if (card) selectPalette(card);
            syncLargeControls();
        });
        document.getElementById('themeLargeFontHeading')?.addEventListener('change', () => largeFont('themeLargeFontHeading', 'selFontHeading', 'previewHeading'));
        document.getElementById('themeLargeFontBody')?.addEventListener('change', () => largeFont('themeLargeFontBody', 'selFontBody', 'previewBody'));
        document.querySelectorAll('.theme-large-mode').forEach(b => b.addEventListener('click', () => {
            const radio = document.getElementById(b.dataset.largeMode === 'dark' ? 'modeDark' : 'modeLight');
            if (radio) radio.checked = true;
            updatePreview();
            refreshThemeState();
            syncLargeControls();
        }));
    }

    // Canlı önizleme ekrandayken alttaki küçük kart gizlenir (telefonda ikisi birden görünmesin).
    document.addEventListener('DOMContentLoaded', function () {
        const dock = document.getElementById('themePreviewDock');
        const big = document.getElementById('themeLive');
        if (!dock || !big || !('IntersectionObserver' in window)) return;
        new IntersectionObserver(function (entries) {
            dock.classList.toggle('is-hidden', entries[0].isIntersecting);
        }).observe(big);
    });

    // Inline onclick/onchange attribute'ları global scope'tan çağrıldığı için window'a bağlanıyor.
    window.syncPickerToText = syncPickerToText;
    // ── Hero slaytı boyut uyarısı (25.09.2026) ──
    // Hero tam ekran ve object-fit:cover; küçük ya da yatay olmayan fotoğraf büyütülüp kırpılır,
    // ön yüzde bulanık ve fazla yakın görünür. Orijinal dosyanın ölçüsüne bakılıp uyarı basılır.
    document.querySelectorAll('[data-hero-original]').forEach(function (item) {
        var warn = item.querySelector('.hero-slide-admin-warn');
        if (!warn) return;
        var probe = new Image();
        probe.onload = function () {
            var w = probe.naturalWidth, h = probe.naturalHeight;
            if (!w || !h) return;
            var problems = [];
            if (w < 1600) problems.push('düşük çözünürlük');
            if (w / h < 1.3) problems.push('yatay değil');
            if (problems.length === 0) return;
            warn.textContent = w + '×' + h + ' · ' + problems.join(', ');
            warn.title = 'Önerilen: en az 1920×1080 yatay fotoğraf. Bu fotoğraf ön yüzde büyütülüp kırpılır.';
            warn.hidden = false;
        };
        probe.src = item.dataset.heroOriginal;
    });

    window.syncTextToPicker = syncTextToPicker;
    window.updateRadius = updateRadius;
    window.updateFontPreview = updateFontPreview;
    window.updatePreview = updatePreview;
})();
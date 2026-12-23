// Ortak kısa bildirim (toast), 13.11.2026. Platform konsolu, otel paneli ve kurulum sihirbazındaki her işlem sonucu
// yalnız bununla gösterilir (sayfaya gömülü üst bant ya da bölüm içi mesaj yok). Görünüm: wwwroot/css/toast.css.
//
//   Toast.show({ type: 'success'|'error'|'warning'|'info', text, timeout })   timeout ms; 0 = kullanıcı kapatana kadar
//   Toast.success(text) / Toast.error(text) / Toast.warning(text) / Toast.info(text)
//   Toast.fromDocument(doc)   doc içindeki sunucu bildirimlerini ([data-toast-data] > [data-toast-type]) gösterir
//   Toast.defer(list)         sonraki sayfa yüklemesinde gösterilecek bildirimler (yönlendirme/yenileme öncesi)
//
// Sunucu bildirimleri: düzen sayfaları _Toasts.cshtml ile TempData mesajlarını gizli bir veri bloğu olarak yazar;
// bu betik sayfa açılınca onları gösterir. partial-submit.js yerinde kayıttan sonra dönen sayfanın bloğunu okur.
//
// Davranış: masaüstünde sağ üstte üst çubuğun altında ([data-toast-anchor]), telefonda (≤576px) üstte tam genişlik.
// En yeni üstte, en fazla 3 görünür. Başarı/bilgi ~4 sn, uyarı ~6 sn sonra kapanır; hata kullanıcı kapatana kadar
// kalır. Üzerine gelince ya da odaklanınca süre durur. Metin her zaman düz yazıdır (textContent).
(() => {
    'use strict';
    // Aynı belgede ikinci kez yüklenirse çalışmaz. document.write ile yeniden yazılan belgede (partial-submit.js, başka
    // sayfa çizildiğinde) eski kök öğe kopmuştur; modül yeniden kurulur ve yeni belgenin bildirimlerini gösterir.
    if (window.Toast && window.Toast.current()) return;
    const root = document.documentElement;

    const DURATIONS = { success: 4000, info: 4000, warning: 6000, error: 0 };
    const ICONS = { success: 'bi-check-circle-fill', info: 'bi-info-circle-fill', warning: 'bi-exclamation-triangle-fill', error: 'bi-exclamation-octagon-fill' };
    const ALIASES = { danger: 'error', err: 'error', fail: 'error', ok: 'success', warn: 'warning' };
    const MAX_VISIBLE = 3;
    const DEFER_KEY = 'ivaToastQueue';

    const normalizeType = type => {
        const t = String(type || 'info').toLowerCase();
        const mapped = ALIASES[t] || t;
        return Object.prototype.hasOwnProperty.call(DURATIONS, mapped) ? mapped : 'info';
    };

    let stack = null;
    const entries = [];

    const placeStack = () => {
        if (!stack) return;
        // Üst çubuk ve sabit menü düğmesi ([data-toast-anchor], panelde telefonda kayan menü düğmesi de) görünüyorsa
        // bildirimler en alttakinin altında durur; hepsi ekrandan çıktıysa sayfanın üstüne yaslanır. Böylece menü
        // düğmesinin üstü hiçbir kaydırma konumunda kapanmaz.
        let top = 12;
        document.querySelectorAll('[data-toast-anchor]').forEach(anchor => {
            const rect = anchor.getBoundingClientRect();
            if (rect.height > 0 && rect.bottom > 0) top = Math.max(top, Math.round(rect.bottom) + 8);
        });
        stack.style.setProperty('--toast-top', top + 'px');
    };

    let placing = false;
    const onScroll = () => {
        if (placing || entries.length === 0) return;
        placing = true;
        requestAnimationFrame(() => { placing = false; placeStack(); });
    };

    // Açık bir modal <dialog> (showModal) üst katmandadır; bildirim onun altında kalıp kapatılamaz olmasın diye yığın
    // o pencerenin içine taşınır, pencere kapanınca sayfaya geri döner. Bootstrap modallarının üstünde z-index ile durur.
    const hostFor = () => {
        const open = [...document.querySelectorAll('dialog[open]')].filter(d => { try { return d.matches(':modal'); } catch { return false; } });
        return open[open.length - 1] || document.body;
    };

    const ensureStack = () => {
        if (!stack || !stack.isConnected) {
            stack = document.createElement('div');
            stack.className = 'iva-toast-stack';
            stack.id = 'ivaToastStack';
            document.body.appendChild(stack);
            window.addEventListener('scroll', onScroll, { passive: true });
            window.addEventListener('resize', onScroll, { passive: true });
        }
        const host = hostFor();
        if (stack.parentNode !== host) {
            host.appendChild(stack);
            if (host !== document.body)
                host.addEventListener('close', () => { if (stack.parentNode === host) document.body.appendChild(stack); }, { once: true });
        }
        return stack;
    };

    const reducedMotion = () => window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    const startTimer = entry => {
        if (entry.remaining <= 0 || entry.timer || entry.paused) return;
        entry.startedAt = Date.now();
        entry.timer = setTimeout(() => dismiss(entry), entry.remaining);
    };

    const pauseTimer = entry => {
        if (!entry.timer) return;
        clearTimeout(entry.timer);
        entry.timer = null;
        entry.remaining = Math.max(1000, entry.remaining - (Date.now() - entry.startedAt));
    };

    const dismiss = entry => {
        const index = entries.indexOf(entry);
        if (index < 0) return;
        entries.splice(index, 1);
        if (entry.timer) clearTimeout(entry.timer);
        const node = entry.node;
        // Kapatılan bildirimdeki odak kaybolmasın: bir sonraki bildirime ya da sayfaya bırakılır.
        const hadFocus = node.contains(document.activeElement);
        const done = () => node.remove();
        if (reducedMotion()) done();
        else { node.classList.add('is-leaving'); setTimeout(done, 150); }
        if (hadFocus) {
            const next = entries[0]?.node.querySelector('.iva-toast-close');
            if (next) next.focus({ preventScroll: true });
            else if (document.activeElement && node.contains(document.activeElement)) document.activeElement.blur();
        }
    };

    const show = (options, maybeType) => {
        const opts = typeof options === 'string' ? { text: options, type: maybeType } : (options || {});
        const text = String(opts.text ?? opts.message ?? '').trim();
        if (!text || !document.body) return null;
        const type = normalizeType(opts.type);
        const duration = typeof opts.timeout === 'number' && opts.timeout >= 0 ? opts.timeout : DURATIONS[type];

        // Aynı bildirim zaten görünüyorsa yenisi eklenmez: eskisi kaldırılır, yenisi en üste gelir (süre baştan).
        entries.filter(e => e.type === type && e.text === text).forEach(dismiss);

        const node = document.createElement('div');
        node.className = 'iva-toast is-' + type;
        node.setAttribute('role', type === 'error' ? 'alert' : 'status');
        node.setAttribute('aria-live', type === 'error' ? 'assertive' : 'polite');
        node.setAttribute('aria-atomic', 'true');

        const icon = document.createElement('i');
        icon.className = 'iva-toast-icon bi ' + ICONS[type];
        icon.setAttribute('aria-hidden', 'true');
        const body = document.createElement('div');
        body.className = 'iva-toast-text';
        body.textContent = text;
        const close = document.createElement('button');
        close.type = 'button';
        close.className = 'iva-toast-close';
        close.setAttribute('aria-label', 'Bildirimi kapat');
        close.textContent = '×';
        node.append(icon, body, close);

        const entry = { node, type, text, remaining: duration, timer: null, startedAt: 0, paused: false, hover: false, focus: false };
        const sync = () => {
            entry.paused = entry.hover || entry.focus;
            if (entry.paused) pauseTimer(entry); else startTimer(entry);
        };
        close.addEventListener('click', () => dismiss(entry));
        node.addEventListener('mouseenter', () => { entry.hover = true; sync(); });
        node.addEventListener('mouseleave', () => { entry.hover = false; sync(); });
        node.addEventListener('focusin', () => { entry.focus = true; sync(); });
        node.addEventListener('focusout', event => { if (!node.contains(event.relatedTarget)) { entry.focus = false; sync(); } });
        node.addEventListener('keydown', event => { if (event.key === 'Escape') { event.stopPropagation(); dismiss(entry); } });

        ensureStack().prepend(node);
        entries.unshift(entry);
        placeStack();

        // En fazla 3 görünür: önce kendiliğinden kapanacak en eski bildirim, yoksa en eskisi düşer.
        while (entries.length > MAX_VISIBLE) {
            const victim = [...entries].reverse().find(e => e.type !== 'error') || entries[entries.length - 1];
            dismiss(victim);
        }
        startTimer(entry);
        return { close: () => dismiss(entry) };
    };

    const readDocument = (doc, markShown) => {
        const list = [];
        (doc || document).querySelectorAll(markShown ? '[data-toast-data]:not([data-toast-shown])' : '[data-toast-data]').forEach(block => {
            if (markShown) block.setAttribute('data-toast-shown', '');
            block.querySelectorAll('[data-toast-type]').forEach(item => {
                list.push({ type: item.getAttribute('data-toast-type'), text: item.textContent });
            });
        });
        return list;
    };

    // Ekrandaki belge için blok bir kez gösterilir (işaretlenir); fetch ile alınan belge her çağrıda okunur.
    const fromDocument = doc => {
        const list = readDocument(doc || document, !doc || doc === document);
        list.forEach(item => show(item));
        return list.length;
    };

    const storage = (() => { try { const s = window.sessionStorage; s.getItem(DEFER_KEY); return s; } catch { return null; } })();

    const defer = list => {
        const items = (Array.isArray(list) ? list : [list]).filter(item => item && String(item.text || '').trim());
        if (items.length === 0) return;
        if (!storage) return;
        try {
            const saved = JSON.parse(storage.getItem(DEFER_KEY) || 'null');
            const all = (saved && Array.isArray(saved.items) ? saved.items : []).concat(items.map(i => ({ type: normalizeType(i.type), text: String(i.text) })));
            storage.setItem(DEFER_KEY, JSON.stringify({ t: Date.now(), items: all.slice(-MAX_VISIBLE) }));
        } catch { /* kota ya da gizli mod: bildirim düşer, işlem etkilenmez */ }
    };

    const takeDeferred = () => {
        if (!storage) return [];
        try {
            const raw = storage.getItem(DEFER_KEY);
            storage.removeItem(DEFER_KEY);
            const saved = JSON.parse(raw || 'null');
            if (!saved || !Array.isArray(saved.items) || Date.now() - (saved.t || 0) > 60 * 1000) return [];
            return saved.items;
        } catch { return []; }
    };

    window.Toast = {
        show,
        success: text => show({ type: 'success', text }),
        info: text => show({ type: 'info', text }),
        warning: text => show({ type: 'warning', text }),
        error: text => show({ type: 'error', text }),
        fromDocument,
        read: doc => readDocument(doc, false),
        defer,
        current: () => !!root && root.isConnected
    };

    const boot = () => {
        takeDeferred().forEach(item => show(item));
        fromDocument(document);
    };
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot, { once: true });
    else boot();
})();

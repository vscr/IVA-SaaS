// ===== Ortak oda galerisi (docs/GUEST_ROOM_CARDS.md §6, 15.11.2026) =====
// Oda sayfası (Room/Details) ile rezervasyon sihirbazının oda penceresi AYNI modülü kullanır; iki yerde ayrı galeri kodu yok.
//   • Satır içi galeri: büyük görsel + küçük resimler; önceki/sonraki (sonda başa döner), kaydırma, ← / → ve "1 / N".
//   • Tam ekran görüntüleyici: büyük görsele tıklayınca açılır; oklar, kaydırma, ← / → / Esc, "1 / N". Yerel <dialog>
//     (showModal) içinde: arka plan etkisiz, Tab pencerede döner, kapanınca odak açan düğmeye döner. Sihirbazın oda
//     penceresinin (o da <dialog>) üstünde açılır.
// İşaretleme sözleşmesi (sunucu Razor'da ya da markup() ile aynı öznitelikler):
//   [data-rg] kök · [data-rg-stage] kaydırma alanı · [data-rg-open] büyük görsel düğmesi · [data-rg-main] <img>
//   [data-rg-video] <video> (yalnız videolu galeride) · [data-rg-step="-1|1"] · [data-rg-pos] · [data-rg-thumb="i"]
// Öğe: { src (sahne), full (tam ekran, yoksa src), thumb, alt, isVideo }. Kütüphane yok. Saf kurallar ve durum DOM'suz
// denenebilir (IVA.HotelManagement.Tests/js/room-gallery.test.js).
(function (global) {
    'use strict';

    var Rules = {
        // Sonda başa, başta sona döner; tek ya da hiç fotoğraf yoksa 0.
        index: function (index, delta, count) {
            if (!count || count < 1) return 0;
            return ((((index || 0) + (delta || 0)) % count) + count) % count;
        },
        position: function (index, count) { return count ? (index + 1) + ' / ' + count : ''; },
        // Kaydırma: yatay hareket eşiği geçip dikeyden baskınsa bir adım. Soldan sağa dilde sola kaydırma "sonraki";
        // sağdan sola dilde (ar) tersi. Ok tuşları da aynı yönü izler.
        swipeStep: function (dx, dy, threshold, rtl) {
            if (Math.abs(dx) < (threshold || 40) || Math.abs(dx) <= Math.abs(dy)) return 0;
            var step = dx < 0 ? 1 : -1;
            return rtl ? -step : step;
        },
        keyStep: function (key, rtl) {
            var step = key === 'ArrowRight' ? 1 : key === 'ArrowLeft' ? -1 : 0;
            return rtl ? -step : step;
        },
        // Görüntüleyicide tuş: Esc kapatır, oklar dil yönüyle bir adım; diğer tuşlar bir şey yapmaz.
        viewerKey: function (key, rtl) {
            if (key === 'Escape' || key === 'Esc') return { close: true, step: 0 };
            return { close: false, step: Rules.keyStep(key, rtl) };
        },
        // Tab odak tuzağı: sondan başa, baştan sona sarar; arada tarayıcıya bırakılır (-1).
        trapIndex: function (current, count, shift) {
            if (count <= 0) return -1;
            if (current < 0) return shift ? count - 1 : 0;
            if (shift && current === 0) return count - 1;
            if (!shift && current === count - 1) return 0;
            return -1;
        },
        fmt: function (template) {
            var args = Array.prototype.slice.call(arguments, 1);
            return String(template || '').replace(/\{(\d+)\}/g, function (_, i) { return args[i] !== undefined ? String(args[i]) : ''; });
        }
    };

    // Galeri durumu (DOM'suz): satır içi galeri ve görüntüleyici aynı durum kurallarıyla çalışır.
    function State(count, start) {
        var s = { count: count || 0, index: 0 };
        s.go = function (i) { s.index = Rules.index(i, 0, s.count); return s.index; };
        s.step = function (delta) { if (s.count > 1 && delta) s.index = Rules.index(s.index, delta, s.count); return s.index; };
        s.position = function () { return Rules.position(s.index, s.count); };
        // Tuşla adım: yalnız ok tuşları; değişirse true.
        s.key = function (key, rtl) {
            var d = Rules.keyStep(key, rtl);
            if (!d || s.count < 2) return false;
            s.step(d);
            return true;
        };
        s.go(start || 0);
        return s;
    }

    var api = { rules: Rules, state: State };
    global.RoomGallery = api;

    function esc(v) {
        return String(v == null ? '' : v).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }
    // ----- İşaretleme (sihirbaz penceresi JS ile çizer; oda sayfası aynı yapıyı sunucuda basar) -----
    // S: { label ("{0} fotoğrafları"), prev, next, open, photoPosition ("Fotoğraf {0} / {1}") }
    api.markup = function (items, S, opts) {
        items = items || [];
        S = S || {};
        opts = opts || {};
        if (!items.length) return '';
        var first = items[0];
        var multi = items.length > 1;
        var hasVideo = items.some(function (x) { return x.isVideo; });
        var w = opts.width || 960, h = opts.height || 640;
        var html = '<div class="rg' + (opts.className ? ' ' + esc(opts.className) : '') + '" data-rg role="group" aria-label="' + esc(Rules.fmt(S.label, opts.name || '')) + '">' +
            '<div class="rg-stage" data-rg-stage>' +
            '<button type="button" class="rg-open" data-rg-open aria-label="' + esc(S.open) + '"' + (first.isVideo ? ' hidden' : '') + '>' +
            '<img class="rg-main" data-rg-main src="' + esc(first.isVideo ? '' : first.src) + '" alt="' + esc(first.alt) + '" width="' + w + '" height="' + h + '" decoding="async" /></button>';
        if (hasVideo) html += '<video class="rg-main rg-video" data-rg-video controls playsinline preload="none"' + (first.isVideo ? ' src="' + esc(first.src) + '"' : ' hidden') + '></video>';
        if (multi) {
            html += '<button type="button" class="rg-nav rg-prev" data-rg-step="-1" aria-label="' + esc(S.prev) + '"><i class="bi bi-chevron-left" aria-hidden="true"></i></button>' +
                '<button type="button" class="rg-nav rg-next" data-rg-step="1" aria-label="' + esc(S.next) + '"><i class="bi bi-chevron-right" aria-hidden="true"></i></button>' +
                '<span class="rg-pos" data-rg-pos aria-live="polite" aria-atomic="true">' + esc(Rules.position(0, items.length)) + '</span>';
        }
        html += '</div>';
        if (multi) {
            html += '<ul class="rg-thumbs">' + items.map(function (im, i) {
                var inner = im.isVideo
                    ? '<span class="rg-thumb-video" aria-hidden="true"><i class="bi bi-play-circle-fill"></i></span>'
                    : '<img src="' + esc(im.thumb || im.src) + '" alt="" width="120" height="90" loading="lazy" decoding="async" />';
                return '<li><button type="button" class="rg-thumb" data-rg-thumb="' + i + '" aria-pressed="' + (i === 0) + '" aria-label="' + esc(Rules.fmt(S.photoPosition, i + 1, items.length)) + '">' + inner + '</button></li>';
            }).join('') + '</ul>';
        }
        return html + '</div>';
    };

    if (typeof document === 'undefined' || !document.createElement) return;

    function isRtl() { return document.documentElement.getAttribute('dir') === 'rtl'; }
    function formField(el) { return !!(el && el.matches && el.matches('input, select, textarea, [contenteditable="true"]')); }

    // ----- Satır içi galeri -----
    // opts: { strings (görüntüleyici metinleri dahil), keyScope (ok tuşlarını dinleyen öğe; varsayılan kök), name }
    api.mount = function (el, items, opts) {
        if (!el || !items || !items.length) return null;
        opts = opts || {};
        var st = State(items.length, 0);
        var main = el.querySelector('[data-rg-main]');
        var video = el.querySelector('[data-rg-video]');
        var openBtn = el.querySelector('[data-rg-open]');
        var pos = el.querySelector('[data-rg-pos]');
        var thumbs = Array.prototype.slice.call(el.querySelectorAll('[data-rg-thumb]'));

        function keepThumbVisible(t) {
            var list = t.closest ? t.closest('.rg-thumbs') : null;
            if (!list || !list.getBoundingClientRect) return;
            // Yalnız yatay: sayfa (ya da pencere gövdesi) dikeyde kaymaz.
            var lr = list.getBoundingClientRect(), tr = t.getBoundingClientRect();
            if (tr.left < lr.left) list.scrollLeft -= (lr.left - tr.left) + 8;
            else if (tr.right > lr.right) list.scrollLeft += (tr.right - lr.right) + 8;
        }

        function render() {
            var it = items[st.index];
            if (it.isVideo && video) {
                if (openBtn) openBtn.hidden = true;
                video.hidden = false;
                if (video.getAttribute('src') !== it.src) { video.preload = 'metadata'; video.src = it.src; }
            } else {
                if (video) { try { video.pause(); } catch (e) { /* yok say */ } video.hidden = true; video.removeAttribute('src'); }
                if (openBtn) openBtn.hidden = false;
                if (main) {
                    if (main.getAttribute('src') !== it.src) main.src = it.src;
                    main.alt = it.alt || '';
                }
            }
            if (pos) pos.textContent = st.position();
            thumbs.forEach(function (t) {
                var on = parseInt(t.getAttribute('data-rg-thumb'), 10) === st.index;
                t.setAttribute('aria-pressed', on ? 'true' : 'false');
                if (on) keepThumbVisible(t);
            });
            // Sonraki fotoğraf önceden yüklenir: geçişte boş kare görünmez.
            var next = items[Rules.index(st.index, 1, items.length)];
            if (next && !next.isVideo && next.src !== it.src && typeof Image !== 'undefined') { var pre = new Image(); pre.src = next.src; }
        }

        function go(i) { st.go(i); render(); }
        function step(d) { if (items.length > 1 && d) { st.step(d); render(); } }

        el.querySelectorAll('[data-rg-step]').forEach(function (b) {
            b.addEventListener('click', function () { step(parseInt(b.getAttribute('data-rg-step'), 10)); });
        });
        thumbs.forEach(function (t) {
            t.addEventListener('click', function () { go(parseInt(t.getAttribute('data-rg-thumb'), 10)); });
        });
        if (openBtn) openBtn.addEventListener('click', function () { open(openBtn); });

        var stage = el.querySelector('[data-rg-stage]');
        if (stage) {
            var start = null;
            stage.addEventListener('touchstart', function (e) {
                var t = e.touches[0];
                start = e.touches.length === 1 ? { x: t.clientX, y: t.clientY } : null;
            }, { passive: true });
            stage.addEventListener('touchend', function (e) {
                if (!start) return;
                var t = e.changedTouches[0];
                step(Rules.swipeStep(t.clientX - start.x, t.clientY - start.y, 40, isRtl()));
                start = null;
            }, { passive: true });
        }

        // Pencere yeniden çizilince eski galeri belgeden çıkar: dinleyicisi kendini kaldırır (yeni galeriyle çakışmaz).
        var keyScope = opts.keyScope || el;
        keyScope.addEventListener('keydown', function onKey(e) {
            if (!document.contains(el)) { keyScope.removeEventListener('keydown', onKey); return; }
            if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
            if (e.defaultPrevented || formField(e.target) || items.length < 2) return;
            if (viewer && viewer.dlg.contains(e.target)) return;
            e.preventDefault();
            step(Rules.keyStep(e.key, isRtl()));
        });

        function open(opener) {
            api.openViewer(items, st.index, opener || openBtn, {
                strings: opts.strings, name: opts.name,
                onClose: function (index) { go(index); }
            });
        }

        return { go: go, step: step, open: open, index: function () { return st.index; }, count: items.length };
    };

    // ----- Tam ekran görüntüleyici (tek örnek; ilk açılışta kurulur) -----
    var viewer = null;

    function focusables(root) {
        return Array.prototype.filter.call(root.querySelectorAll('button:not([disabled]), video[controls], a[href]'), function (x) {
            return !x.hidden && x.getClientRects().length > 0;
        });
    }

    function buildViewer() {
        var dlg = document.createElement('dialog');
        dlg.className = 'rg-viewer';
        dlg.setAttribute('aria-modal', 'true');
        dlg.innerHTML =
            '<div class="rg-viewer-stage" data-rgv-stage>' +
            '<img class="rg-viewer-media" data-rgv-img alt="" decoding="async" />' +
            '<video class="rg-viewer-media" data-rgv-video controls playsinline preload="metadata" hidden></video>' +
            '</div>' +
            '<button type="button" class="rg-viewer-btn rg-viewer-close" data-rgv-close><i class="bi bi-x-lg" aria-hidden="true"></i></button>' +
            '<button type="button" class="rg-viewer-btn rg-viewer-nav rg-viewer-prev" data-rgv-step="-1"><i class="bi bi-chevron-left" aria-hidden="true"></i></button>' +
            '<button type="button" class="rg-viewer-btn rg-viewer-nav rg-viewer-next" data-rgv-step="1"><i class="bi bi-chevron-right" aria-hidden="true"></i></button>' +
            '<p class="rg-viewer-bar"><span class="rg-viewer-caption" data-rgv-caption></span>' +
            '<span class="rg-viewer-count" data-rgv-count aria-live="polite" aria-atomic="true"></span></p>';
        document.body.appendChild(dlg);

        var v = {
            dlg: dlg,
            img: dlg.querySelector('[data-rgv-img]'),
            video: dlg.querySelector('[data-rgv-video]'),
            caption: dlg.querySelector('[data-rgv-caption]'),
            count: dlg.querySelector('[data-rgv-count]'),
            closeBtn: dlg.querySelector('[data-rgv-close]'),
            stepBtns: Array.prototype.slice.call(dlg.querySelectorAll('[data-rgv-step]')),
            session: null
        };

        v.render = function () {
            var s = v.session;
            if (!s) return;
            var it = s.items[s.st.index];
            if (it.isVideo) {
                v.img.hidden = true;
                v.video.hidden = false;
                if (v.video.getAttribute('src') !== it.src) v.video.src = it.src;
            } else {
                try { v.video.pause(); } catch (e) { /* yok say */ }
                v.video.hidden = true;
                v.video.removeAttribute('src');
                v.img.hidden = false;
                v.img.src = it.full || it.src;
                v.img.alt = it.alt || '';
            }
            v.caption.textContent = it.alt || '';
            v.count.textContent = s.st.position();
            var next = s.items[Rules.index(s.st.index, 1, s.items.length)];
            if (next && !next.isVideo && typeof Image !== 'undefined') { var pre = new Image(); pre.src = next.full || next.src; }
        };
        v.step = function (d) {
            if (!v.session || v.session.items.length < 2 || !d) return;
            v.session.st.step(d);
            v.render();
        };
        v.close = function () {
            if (!v.session) return;
            if (typeof dlg.close === 'function' && dlg.open) dlg.close(); else { dlg.removeAttribute('open'); v.finish(); }
        };
        v.finish = function () {
            var s = v.session;
            if (!s) return;
            v.session = null;
            try { v.video.pause(); } catch (e) { /* yok say */ }
            v.video.removeAttribute('src');
            document.documentElement.classList.remove('rg-viewer-open');
            if (s.onClose) s.onClose(s.st.index);
            if (s.opener && document.contains(s.opener) && s.opener.focus) s.opener.focus();
        };

        v.closeBtn.addEventListener('click', v.close);
        v.stepBtns.forEach(function (b) {
            b.addEventListener('click', function () { v.step(parseInt(b.getAttribute('data-rgv-step'), 10)); });
        });
        // Fotoğrafın dışındaki boş alana tıklayınca kapanır.
        dlg.addEventListener('click', function (e) {
            if (e.target === dlg || (e.target && e.target.hasAttribute && e.target.hasAttribute('data-rgv-stage'))) v.close();
        });
        dlg.addEventListener('close', v.finish);
        // Yerel Esc (cancel) bizim kapanışımızdan geçer: odak açan düğmeye döner.
        dlg.addEventListener('cancel', function (e) { e.preventDefault(); v.close(); });
        dlg.addEventListener('keydown', function (e) {
            if (e.key === 'Tab') {
                var list = focusables(dlg);
                if (!list.length) { e.preventDefault(); return; }
                var target = Rules.trapIndex(list.indexOf(document.activeElement), list.length, e.shiftKey);
                if (target >= 0) { e.preventDefault(); list[target].focus(); }
                return;
            }
            var k = Rules.viewerKey(e.key, isRtl());
            if (k.close) { e.preventDefault(); e.stopPropagation(); v.close(); return; }
            if (k.step && e.target !== v.video) { e.preventDefault(); v.step(k.step); }
        });
        var start = null;
        dlg.addEventListener('touchstart', function (e) {
            var t = e.touches[0];
            start = e.touches.length === 1 ? { x: t.clientX, y: t.clientY } : null;
        }, { passive: true });
        dlg.addEventListener('touchend', function (e) {
            if (!start) return;
            var t = e.changedTouches[0];
            v.step(Rules.swipeStep(t.clientX - start.x, t.clientY - start.y, 40, isRtl()));
            start = null;
        }, { passive: true });
        return v;
    }

    // S: { viewer ("{0} fotoğrafları — tam ekran"), close, prev, next }
    api.openViewer = function (items, index, opener, opts) {
        if (!items || !items.length) return;
        opts = opts || {};
        var S = opts.strings || {};
        if (!viewer) viewer = buildViewer();
        var v = viewer;
        v.session = { items: items, st: State(items.length, index), opener: opener || document.activeElement, onClose: opts.onClose };
        v.dlg.setAttribute('aria-label', Rules.fmt(S.viewer || S.label || '{0}', opts.name || ''));
        v.closeBtn.setAttribute('aria-label', S.close || 'Close');
        v.stepBtns[0].setAttribute('aria-label', S.prev || '');
        v.stepBtns[1].setAttribute('aria-label', S.next || '');
        v.stepBtns.forEach(function (b) { b.hidden = items.length < 2; });
        v.count.hidden = items.length < 2;
        v.render();
        document.documentElement.classList.add('rg-viewer-open');
        if (!v.dlg.open) {
            if (typeof v.dlg.showModal === 'function') v.dlg.showModal(); else v.dlg.setAttribute('open', '');
        }
        v.closeBtn.focus();
    };
    api.closeViewer = function () { if (viewer) viewer.close(); };
})(typeof window !== 'undefined' ? window : this);

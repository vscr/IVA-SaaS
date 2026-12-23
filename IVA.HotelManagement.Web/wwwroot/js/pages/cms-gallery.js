// CMS galeri sayfası — büyütme (lightbox).
// Görseller sayfada zaten sıralı basılır; bu dosya yalnızca tıklayınca büyütme ekler.
// Klavye: ← → gezinme, Esc kapatma; dokunmatikte yatay kaydırma; "1 / 4" sayacı; kapanınca odak tıklanan görsele döner.
(function () {
    'use strict';

    document.addEventListener('DOMContentLoaded', function () {
        var box = document.getElementById('cmsLightbox');
        var img = document.getElementById('cmsLightboxImg');
        var caption = document.getElementById('cmsLightboxCaption');
        var counter = document.getElementById('cmsLightboxCounter');
        var opener = null;
        if (!box || !img) return;

        var thumbs = Array.prototype.slice.call(
            document.querySelectorAll('.cms-gallery-item img'));
        if (thumbs.length === 0) return;

        var index = 0;

        function show(i) {
            index = (i + thumbs.length) % thumbs.length;
            var source = thumbs[index];
            img.src = source.dataset.full || source.src;
            img.alt = source.alt || '';
            if (caption) caption.textContent = source.dataset.caption || '';
            if (counter) counter.textContent = thumbs.length > 1 ? (index + 1) + ' / ' + thumbs.length : '';
            if (box.hidden) {
                box.hidden = false;
                document.body.style.overflow = 'hidden';
                box.querySelector('.cms-lightbox-close').focus();
            }
        }

        function close() {
            box.hidden = true;
            img.src = '';
            document.body.style.overflow = '';
            if (opener) opener.focus();
        }

        thumbs.forEach(function (thumb, i) {
            thumb.style.cursor = 'zoom-in';
            // Klavyeyle de açılır (Enter / boşluk).
            thumb.tabIndex = 0;
            thumb.setAttribute('role', 'button');
            thumb.addEventListener('click', function () { opener = thumb; show(i); });
            thumb.addEventListener('keydown', function (e) {
                if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); opener = thumb; show(i); }
            });
        });

        box.querySelector('.cms-lightbox-close').addEventListener('click', close);
        box.querySelector('.cms-lightbox-nav.prev').addEventListener('click', function (e) {
            e.stopPropagation();
            show(index - 1);
        });
        box.querySelector('.cms-lightbox-nav.next').addEventListener('click', function (e) {
            e.stopPropagation();
            show(index + 1);
        });

        // Arka plana tıklayınca kapansın (görselin kendisine tıklama kapatmaz)
        box.addEventListener('click', function (e) {
            if (e.target === box) close();
        });

        // Sağdan sola dilde görsel akış ters: sol ok "sonraki"dir.
        var step = document.documentElement.dir === 'rtl' ? -1 : 1;
        // Dokunmatik: yatay 50 px+ kaydırma (RTL'de yön ters).
        var startX = null;
        box.addEventListener('touchstart', function (e) { startX = e.touches[0].clientX; }, { passive: true });
        box.addEventListener('touchend', function (e) {
            if (startX === null) return;
            var dx = e.changedTouches[0].clientX - startX;
            startX = null;
            if (Math.abs(dx) < 50) return;
            show(index + (dx < 0 ? step : -step));
        }, { passive: true });

        document.addEventListener('keydown', function (e) {
            if (box.hidden) return;
            if (e.key === 'Tab') {
                // Odak büyütme penceresinde kalır.
                var f = Array.prototype.slice.call(box.querySelectorAll('button'));
                var at = f.indexOf(document.activeElement);
                if (e.shiftKey && at <= 0) { e.preventDefault(); f[f.length - 1].focus(); }
                else if (!e.shiftKey && at === f.length - 1) { e.preventDefault(); f[0].focus(); }
                return;
            }
            if (e.key === 'Escape') close();
            else if (e.key === 'ArrowLeft') show(index - step);
            else if (e.key === 'ArrowRight') show(index + step);
        });
    });
})();

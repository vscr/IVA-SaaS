// ===== ADMIN DASHBOARD (günlük) — Heritage admin-dashboard-approval.js (T3c) =====
// Sayfa yenilenmeden içerik tazeleme, onay bekleyen rezervasyon önizlemesi + "Onayla" (T3c-2)
// ve Bugün / Takvim sekmeleri (Raporlar sekmesi 16.11.2026'da kaldırıldı). B3 (20.11.2026): tutar gizleme kaldırıldı.
// SaaS farkı: Heritage'daki SignalR canlı sayaçları (/hubs/dashboard) ve "Yeni hareket var" düğmesi taşınmadı (hedefte SignalR yok).
(function () {
    'use strict';

    // ---------- İçerik tazeleme (tam sayfa yenilemeden) ----------
    // Aynı adresi arka planda çekip yalnız #dashRoot içeriğini değiştirir; sayaç tabanı da yenilenir.
    function root() { return document.getElementById('dashRoot'); }

    var refreshing = null;
    function refreshDashboard() {
        if (refreshing) return refreshing;
        refreshing = fetch(location.pathname + location.search, { headers: { 'X-Requested-With': 'XMLHttpRequest' }, cache: 'no-store' })
            .then(function (resp) {
                if (!resp.ok || resp.redirected) throw new Error('refresh');
                return resp.text();
            })
            .then(function (html) {
                var doc = new DOMParser().parseFromString(html, 'text/html');
                var fresh = doc.getElementById('dashRoot');
                var current = root();
                if (!fresh || !current) { location.reload(); return; }
                ['arrivals', 'departures', 'pending', 'occupied'].forEach(function (k) {
                    current.dataset[k] = fresh.dataset[k];
                });
                // Telefonda açılmış katlı bölüm (Son rezervasyonlar) tazelemeden sonra da açık kalsın.
                var opened = Array.prototype.filter.call(current.querySelectorAll('details[id]'), function (d) { return d.open; })
                    .map(function (d) { return d.id; });
                current.innerHTML = fresh.innerHTML;
                opened.forEach(function (id) { var d = document.getElementById(id); if (d) d.open = true; });
                document.dispatchEvent(new CustomEvent("partial:updated"));
            })
            .catch(function () { location.reload(); })
            .finally(function () { refreshing = null; });
        return refreshing;
    }
    window.IvaDashboard = { refresh: refreshDashboard };

    // ---------- Rezervasyon önizlemesi ----------
    var modalEl = document.getElementById('resPreview');
    if (!modalEl || typeof bootstrap === 'undefined') return;   // yetki yok ya da Bootstrap yüklenemedi → bağlantılar detay sayfasına gider

    var modal = bootstrap.Modal.getOrCreateInstance(modalEl);
    var body = modalEl.querySelector('[data-sheet-body]');
    var dialog = modalEl.querySelector('.modal-content');
    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
    var mobileQuery = window.matchMedia('(max-width: 575.98px)');
    var loadSeq = 0;
    var pushedHistory = false;

    function skeleton() {
        return '<div class="rp rp-loading" aria-busy="true">' +
            '<div class="rp-skel rp-skel-head"></div><div class="rp-skel rp-skel-stay"></div>' +
            '<div class="rp-skel rp-skel-line"></div><div class="rp-skel rp-skel-line short"></div>' +
            '<div class="rp-skel rp-skel-btn"></div></div>';
    }

    function errorBox(message, detailUrl) {
        var wrap = document.createElement('div');
        wrap.className = 'rp rp-failed';
        var p = document.createElement('p');
        p.className = 'rp-warning';
        p.textContent = message;
        wrap.appendChild(p);
        if (detailUrl) {
            var a = document.createElement('a');
            a.className = 'btn rp-btn rp-btn-secondary';
            a.href = detailUrl;
            a.textContent = 'Detay sayfasını aç';
            wrap.appendChild(a);
        }
        return wrap;
    }

    function openPreview(id, detailUrl) {
        var seq = ++loadSeq;
        body.hidden = false;
        body.innerHTML = skeleton();
        dialog.style.transform = '';
        modal.show();

        fetch('/Admin/Dashboard/Preview/' + encodeURIComponent(id), { headers: { 'X-Requested-With': 'XMLHttpRequest' }, cache: 'no-store' })
            .then(function (resp) {
                if (resp.redirected) throw new Error('Bu rezervasyonu görme yetkiniz yok.');
                if (resp.status === 404) throw new Error('Rezervasyon bulunamadı; silinmiş olabilir.');
                if (!resp.ok) throw new Error('Önizleme yüklenemedi.');
                return resp.text();
            })
            .then(function (html) {
                if (seq !== loadSeq) return;              // bu arada başka satır açıldı
                body.innerHTML = html;
                var approve = body.querySelector('[data-approve]');
                var focusTarget = approve || body.querySelector('.rp-btn') || modalEl.querySelector('.dash-sheet-close');
                if (focusTarget && !mobileQuery.matches) focusTarget.focus({ preventScroll: true });
            })
            .catch(function (err) {
                if (seq !== loadSeq) return;
                body.innerHTML = '';
                body.appendChild(errorBox(err && err.message ? err.message : 'Önizleme yüklenemedi.', detailUrl));
            });
    }

    window.IvaDashboard.preview = openPreview;

    // Satır tıklaması: önizleme aç. Ctrl/⌘/Shift/orta tık → bağlantının kendisi (yeni sekme vb.)
    document.addEventListener('click', function (e) {
        var row = e.target.closest('a[data-preview]');
        if (!row || !row.dataset.preview) return;
        if (e.defaultPrevented || e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
        e.preventDefault();
        openPreview(row.dataset.preview, row.getAttribute('href'));
    });

    // ---------- Onayla ----------
    function setBusy(btn, busy) {
        btn.disabled = busy;
        btn.classList.toggle('is-busy', busy);
    }

    // Onay sonucu yalnız kısa bildirimdir (wwwroot/js/toast.js); hata kullanıcı kapatana kadar kalır, pencere açık
    // kalır ve yeniden denenebilir.
    function showError(message) {
        window.Toast.error(message);
    }

    body.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-approve]');
        if (!btn || btn.disabled) return;
        setBusy(btn, true);

        var form = new FormData();
        form.append('id', btn.dataset.approve);
        form.append('version', btn.dataset.version);
        if (tokenInput) form.append('__RequestVerificationToken', tokenInput.value);

        fetch('/Admin/Dashboard/Approve', {
            method: 'POST',
            headers: { 'X-Requested-With': 'XMLHttpRequest' },
            body: form
        })
            .then(function (resp) {
                if (resp.redirected) throw new Error('Bu işlem için yetkiniz yok.');
                return resp.json().catch(function () { throw new Error('Sunucu beklenmeyen bir yanıt verdi.'); });
            })
            .then(function (data) {
                if (!data || !data.success) throw new Error((data && data.message) || 'Onaylanamadı.');
                if (navigator.vibrate) { try { navigator.vibrate(15); } catch (err) { } }
                window.Toast.success('Rezervasyon onaylandı.');
                modal.hide();
                refreshDashboard();
            })
            .catch(function (err) {
                setBusy(btn, false);
                showError(err && err.message ? err.message : 'Onaylanamadı; bağlantınızı kontrol edip tekrar deneyin.');
                refreshDashboard();
            });
    });

    // ---------- Mobil: geri tuşu kapatır, aşağı kaydırınca kapanır ----------
    // Geçmiş kaydı açılış BAŞLARKEN eklenir: animasyon bitmeden geri tuşuna basılırsa da sayfadan çıkılmasın.
    modalEl.addEventListener('show.bs.modal', function () {
        if (mobileQuery.matches && !pushedHistory) {
            try { history.pushState({ resPreview: true }, ''); pushedHistory = true; } catch (err) { }
        }
    });
    // Bootstrap açılış animasyonu sürerken hide() çağrısını yok sayar; geri tuşu erken basılırsa
    // kapatma isteği saklanır ve animasyon biter bitmez uygulanır.
    var closeRequested = false;
    modalEl.addEventListener('shown.bs.modal', function () {
        if (closeRequested) { closeRequested = false; modal.hide(); }
    });
    modalEl.addEventListener('hidden.bs.modal', function () {
        closeRequested = false;
        loadSeq++;                                         // kapandıktan sonra gelen yanıt yazılmasın
        body.innerHTML = '';
        dialog.style.transform = '';
        if (pushedHistory) {
            pushedHistory = false;
            if (history.state && history.state.resPreview) history.back();
        }
    });
    window.addEventListener('popstate', function () {
        if (!pushedHistory) return;
        pushedHistory = false;                             // geçmiş kaydı zaten geri alındı
        closeRequested = true;
        modal.hide();
    });

    // Tutamaçtan / içerik en üstteyken aşağı sürükle → kapat (yalnız dokunmatik)
    var startY = null, dragging = false, scrollBox = null;
    dialog.addEventListener('touchstart', function (e) {
        if (!mobileQuery.matches || e.touches.length !== 1) return;
        scrollBox = modalEl.querySelector('.modal-dialog');
        var onGrip = !!e.target.closest('[data-sheet-grip]');
        if (!onGrip && scrollBox && scrollBox.scrollTop > 0) return;   // içerik kaydırılıyor
        startY = e.touches[0].clientY;
        dragging = false;
    }, { passive: true });
    dialog.addEventListener('touchmove', function (e) {
        if (startY === null) return;
        var dy = e.touches[0].clientY - startY;
        if (dy <= 0) { dialog.style.transform = ''; return; }
        dragging = dy > 8;
        if (dragging) dialog.style.transform = 'translateY(' + dy + 'px)';
    }, { passive: true });
    dialog.addEventListener('touchend', function (e) {
        if (startY === null) return;
        var dy = (e.changedTouches[0] ? e.changedTouches[0].clientY : startY) - startY;
        startY = null;
        if (dragging && dy > 110) {
            modal.hide();
        } else {
            dialog.style.transition = 'transform .18s ease';
            dialog.style.transform = '';
            setTimeout(function () { dialog.style.transition = ''; }, 200);
        }
        dragging = false;
    });
})();

// ---------- Bugün / Takvim sekmeleri ----------
// Sayfalar yan yana, yatay kaydırılan bir kapta (scroll-snap): mobilde parmakla sürükleyerek,
// masaüstünde sekmeye tıklayarak geçilir; sayfa yenilenmez, adres değişmez (#takvim).
// Takvim ilk göründüğünde iframe'de, menüsüz gömülü görünümle yüklenir
// (_AdminLayout: html.admin-embed). İframe içindeki kaydırma admin-embed.js'ten mesajla gelir.
(function () {
    'use strict';
    var pager = document.getElementById('dashPager');
    if (!pager) return;
    var tabs = Array.prototype.slice.call(document.querySelectorAll('.dash-tab'));
    var panes = Array.prototype.slice.call(pager.children);
    var indicator = document.querySelector('.dash-tab-indicator');
    var current = 0;
    var reduceMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

    function load(i) {
        var pane = panes[i];
        if (!pane || !pane.dataset.src || pane.querySelector('iframe')) return;
        var frame = document.createElement('iframe');
        frame.src = pane.dataset.src;
        frame.title = pane.dataset.title || '';
        frame.addEventListener('load', function () { pane.classList.add('is-loaded'); });
        pane.appendChild(frame);
    }

    function moveIndicator(i) {
        var tab = tabs[i];
        if (!indicator || !tab) return;
        indicator.style.width = tab.offsetWidth + 'px';
        indicator.style.transform = 'translateX(' + tab.offsetLeft + 'px)';
    }

    function select(i, opts) {
        opts = opts || {};
        i = Math.max(0, Math.min(panes.length - 1, i));
        current = i;
        tabs.forEach(function (t, k) {
            var on = k === i;
            t.classList.toggle('is-active', on);
            t.setAttribute('aria-selected', on ? 'true' : 'false');
            t.tabIndex = on ? 0 : -1;
        });
        panes.forEach(function (p, k) {
            if (k === i) p.removeAttribute('inert'); else p.setAttribute('inert', '');
        });
        moveIndicator(i);
        load(i);
        var hash = tabs[i].dataset.hash;
        if (i === 0 && /^#res-\d+$/.test(location.hash)) hash = location.hash.slice(1);
        var url = location.pathname + location.search + (hash ? '#' + hash : '');
        if (url !== location.pathname + location.search + location.hash) {
            try { history.replaceState(history.state, '', url); } catch (e) { }
        }
        if (opts.scroll) {
            scrollTarget = i;
            scrollTargetUntil = Date.now() + 1500;
            pager.scrollTo({ left: i * pager.clientWidth, behavior: opts.instant || reduceMotion ? 'auto' : 'smooth' });
        }
    }

    tabs.forEach(function (tab, i) {
        tab.addEventListener('click', function (e) {
            if (e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;   // yeni sekmede aç: bağlantı kendi işini yapsın
            e.preventDefault();
            select(i, { scroll: true });
        });
        tab.addEventListener('keydown', function (e) {
            var next = e.key === 'ArrowRight' ? i + 1 : e.key === 'ArrowLeft' ? i - 1
                : e.key === 'Home' ? 0 : e.key === 'End' ? tabs.length - 1 : null;
            if (next === null) return;
            e.preventDefault();
            next = Math.max(0, Math.min(tabs.length - 1, next));
            tabs[next].focus();
            select(next, { scroll: true });
        });
    });

    // Parmakla kaydırma: kaydırma sürerken yaklaşılan sayfa önden yüklenir, durunca sekme eşlenir.
    // 03.10.2026: sekme/mesajla başlayan yumuşak kaydırma sürerken ara konum sekme sayılmaz. Yavaş cihazda
    // (ya da yük altında) iki kare arası 90 ms'yi aşınca animasyonun ortasında önceki sekme seçiliyor, adres
    // (#raporlar → #takvim) ve vurgu geri atlıyordu. Hedefe varılana ya da süre dolana dek (parmak araya girdiyse)
    // eşleme ertelenir.
    var settleTimer = null;
    var scrollTarget = null, scrollTargetUntil = 0;
    function settle() {
        var pos = pager.scrollLeft / pager.clientWidth;
        if (scrollTarget !== null) {
            if (Math.abs(pos - scrollTarget) < 0.01 || Date.now() > scrollTargetUntil) scrollTarget = null;
            else { settleTimer = setTimeout(settle, 120); return; }
        }
        var i = Math.round(pos);
        if (i !== current) select(i);
    }
    pager.addEventListener('scroll', function () {
        var pos = pager.scrollLeft / pager.clientWidth;
        load(Math.floor(pos));
        load(Math.ceil(pos));
        clearTimeout(settleTimer);
        settleTimer = setTimeout(settle, 90);
    }, { passive: true });

    // Gömülü sayfadaki (iframe) yatay kaydırma hareketi
    window.addEventListener('message', function (e) {
        if (e.origin !== location.origin || !e.data || e.data.type !== 'dash-swipe') return;
        select(current + (e.data.dir === 'next' ? 1 : -1), { scroll: true });
    });

    window.addEventListener('resize', function () {
        pager.scrollTo({ left: current * pager.clientWidth, behavior: 'auto' });
        moveIndicator(current);
    });

    // Adres (#takvim) ile açılış: ilgili sayfa doğrudan gelir; tanınmayan adres (eski #raporlar) Bugün'de açılır
    var start = new URLSearchParams(location.search).get('tab') === 'calendar' ? 1 : 0;
    if (/^#res-\d+$/.test(location.hash)) start = 0;
    if (location.hash) {
        tabs.forEach(function (t, i) { if (t.dataset.hash && '#' + t.dataset.hash === location.hash) start = i; });
    }
    select(start, { scroll: start > 0, instant: true });
})();

// B3: Son rezervasyonlar (#dashRecent) masaüstünde (≥768 px) hep açık tablo; telefonda katlı başlar ve dokununca açılır.
// Kasa (#todayFinance) ve Oda durumu (#todayRooms) katlanmayan bölümlerdir.
(function () {
    var wide = window.matchMedia('(min-width: 768px)');
    function bind() {
        var recent = document.getElementById('dashRecent');
        if (!recent) return;
        if (wide.matches) recent.open = true;
        if (recent.dataset.foldBound) return;
        recent.dataset.foldBound = 'true';
        recent.querySelector('summary').addEventListener('click', function (event) {
            if (wide.matches) event.preventDefault();
        });
    }
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bind); else bind();
    document.addEventListener('partial:updated', bind);
    if (wide.addEventListener) wide.addEventListener('change', bind);
})();

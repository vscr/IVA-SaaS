// Oda özellik ataması — /Admin/RoomFeatureAssignment/Manage/{roomId}
// 22.11.2026: sayfadaki satır içi betik ve onchange buraya taşındı (CSP satır içi betiği ve on* özniteliklerini engeller).
//  - Sıralama: tutamaçla sürükle-bırak (SortableJS) ya da her satırdaki yukarı/aşağı düğmeleri (telefonda sürüklemek
//    zor olduğu için). İkisi de aynı Reorder ucuna antiforgery belirteciyle gider; kaydedilemezse eski sıraya dönülür
//    ve sunucunun sade `error` metni (409) ya da genel bir cümle kısa bildirim (toast) olarak gösterilir.
//  - Adet: değişince form requestSubmit ile gönderilir; submit olayı tetiklenir, keep-place.js aynı yere döner.
// Saf yardımcılar module.exports ile dışa açılır (node testi DOM olmadan yükler).
(function (root) {
    'use strict';

    var REORDER_URL = '/Admin/RoomFeatureAssignment/Reorder';
    var SAVED = 'Sıralama kaydedildi.';
    var FAILED = 'Sıralama kaydedilemedi. Sayfayı yenileyip yeniden deneyin.';

    function orderedIds(list) {
        return Array.prototype.slice.call(list.querySelectorAll('li[data-id]'))
            .map(function (li) { return parseInt(li.getAttribute('data-id'), 10); })
            .filter(function (id) { return Number.isFinite(id); });
    }

    function sameOrder(a, b) {
        return a.length === b.length && a.every(function (id, i) { return id === b[i]; });
    }

    // deps: { fetch, token(): string, success(text), error(text) }. Sonuç: true = kaydedildi.
    function createReorder(deps) {
        return async function (ids) {
            try {
                var response = await deps.fetch(REORDER_URL, {
                    method: 'POST',
                    credentials: 'same-origin',
                    headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': deps.token() },
                    body: JSON.stringify(ids)
                });
                if (response.ok) { deps.success(SAVED); return true; }
                var message = FAILED;
                if (response.status === 409) {
                    try {
                        var body = await response.json();
                        if (body && typeof body.error === 'string' && body.error.trim() !== '') message = body.error;
                    } catch (e) { /* gövde okunamadıysa genel cümle */ }
                }
                deps.error(message);
                return false;
            } catch (e) {
                deps.error(FAILED);
                return false;
            }
        };
    }

    // Adet alanı: form.submit() submit olayını tetiklemez ve doğrulama yapmaz; requestSubmit ikisini de yapar.
    function autoSubmit(input) {
        var form = input && input.form;
        if (!form) return false;
        if (typeof form.requestSubmit === 'function') form.requestSubmit();
        else form.submit();
        return true;
    }

    // Satırı bir üst/alt komşusuyla yer değiştirir; yer değiştiyse true.
    function move(item, direction) {
        var list = item.parentNode;
        if (!list) return false;
        if (direction === 'up') {
            if (!item.previousElementSibling) return false;
            list.insertBefore(item, item.previousElementSibling);
            return true;
        }
        if (direction === 'down') {
            if (!item.nextElementSibling) return false;
            list.insertBefore(item.nextElementSibling, item);
            return true;
        }
        return false;
    }

    function restoreOrder(list, ids) {
        ids.forEach(function (id) {
            var li = list.querySelector('li[data-id="' + id + '"]');
            if (li) list.appendChild(li);
        });
    }

    var api = { orderedIds: orderedIds, sameOrder: sameOrder, createReorder: createReorder, autoSubmit: autoSubmit,
        move: move, restoreOrder: restoreOrder, REORDER_URL: REORDER_URL, FAILED: FAILED, SAVED: SAVED };
    if (typeof module === 'object' && module.exports) module.exports = api;
    if (typeof document === 'undefined') return;

    function notify(type, text) {
        if (root.Toast && typeof root.Toast[type] === 'function') root.Toast[type](text);
        else if (type === 'error') root.alert(text);
    }

    function token() {
        var input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    var reorder = createReorder({
        fetch: function (url, init) { return root.fetch(url, init); },
        token: token,
        success: function (text) { notify('success', text); },
        error: function (text) { notify('error', text); }
    });

    // İlk satırın "yukarı", son satırın "aşağı" düğmesi kapalı. Kayıt sürerken düğmeler kapatılmaz (odak kaybolmasın);
    // tıklama yalnız yok sayılır (list.dataset.busy).
    function refreshMoveButtons(list) {
        var items = list.querySelectorAll('li[data-id]');
        Array.prototype.forEach.call(items, function (li, i) {
            var up = li.querySelector('[data-move="up"]');
            var down = li.querySelector('[data-move="down"]');
            if (up) up.disabled = i === 0;
            if (down) down.disabled = i === items.length - 1;
        });
    }

    // before: değişiklikten önceki sıra. Kaydedilemezse liste o sıraya döner.
    async function save(list, before, sortable) {
        var after = orderedIds(list);
        if (sameOrder(before, after)) return;
        list.dataset.busy = '1';
        list.setAttribute('aria-busy', 'true');
        if (sortable) sortable.option('disabled', true);
        var ok = await reorder(after);
        if (!ok) restoreOrder(list, before);
        delete list.dataset.busy;
        list.removeAttribute('aria-busy');
        if (sortable) sortable.option('disabled', false);
        refreshMoveButtons(list);
    }

    function init() {
        document.querySelectorAll('[data-feature-sort]').forEach(function (list) {
            var sortable = null;
            var before = null;
            if (root.Sortable && typeof root.Sortable.create === 'function') {
                sortable = root.Sortable.create(list, {
                    animation: 150,
                    handle: '[data-sort-handle]',
                    onStart: function () { before = orderedIds(list); },
                    onEnd: function () { if (before) save(list, before, sortable); before = null; }
                });
            }
            list.addEventListener('click', function (event) {
                var button = event.target.closest('[data-move]');
                if (!button || !list.contains(button) || list.dataset.busy === '1') return;
                var item = button.closest('li[data-id]');
                var start = orderedIds(list);
                if (!item || !move(item, button.getAttribute('data-move'))) return;
                refreshMoveButtons(list);
                // Taşınan satırdaki düğme odağını kaybetmesin (klavye ve ekran okuyucu).
                button.focus({ preventScroll: false });
                save(list, start, sortable);
            });
            refreshMoveButtons(list);
        });

        document.addEventListener('change', function (event) {
            var input = event.target;
            if (input && input.matches && input.matches('input[data-auto-submit]')) autoSubmit(input);
        });
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
    else init();
})(typeof window !== 'undefined' ? window : this);

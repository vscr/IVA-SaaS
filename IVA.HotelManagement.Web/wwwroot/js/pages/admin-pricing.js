// Fiyatlar → Sezonlar → "Satışa kapatma ve en az gece" formu (Heritage admin-pricing.js, T3d; 14.11.2026 kısa form ve onay özeti;
// 23.11.2026 Fiyatlar sayfasına taşındı, davranış aynı).
//
// Güncelleme formu: her değişiklik bir kart (1. oda, 2. tarih, 3. işlem). Kart ekle/kaldır; kart numaraları, form alan adları
// (MVC liste bağlama 0'dan kesintisiz indeks ister) ve kimlikler sıralı tutulur. İşleme göre yalnız o işlemin alanları görünür
// ve gönderilir (gizli alan kapalıdır). Ters tarih bitiş alanının altında anında yazılır (ortak stay-dates.js, bitiş dahil).
// Fiyat artık sezon formunda girilir; kartın işlemleri satışa kapat/aç, en az/en çok gece, giriş/çıkış kapat, satışı durdur.
//
// Onay özeti: "Devam et" formu kaydetmez; aynı alanlar /Admin/RoomManagement/PricingPreview'a gider (yazmaz) ve dönen özet
// (etkilenen oda/gün, eski → yeni) pencerede gösterilir. "Onayla" formu bu kez gerçekten gönderir: partial-submit.js yerinde
// kaydeder (sayfa üste atmaz), sonuç sunucunun kısa bildirimidir.
//
// Oda seçimi: çipler oda tipidir (rows[i].RoomTypeIds; sunucu tipin o anki bütün aktif odalarına açar) ya da tipi olmayan odadır
// (rows[i].RoomIds). "Hepsi" ikisini birlikte seçer. Yerinde kayıttan sonra form yenilendiği için kurulum 'partial:updated'
// olayında tekrarlanır; form olayları belgeye bağlıdır (bir kez).
(function () {
    'use strict';

    // İşlem seçilmemişse kartın ilk işlemi (Satışa kapat).
    function defaultAction(values) { return values && values.length ? values[0] : ''; }

    // Katlı "Diğer" kısmındaki işlemler (_Restrictions.cshtml advancedActions); seçiliyse o kısım açık durur.
    var ADVANCED = ['MaxStay', 'ArrivalDeparture', 'StopSell'];
    function isAdvanced(action) { return ADVANCED.indexOf(action) >= 0; }

    if (typeof module === 'object' && module.exports) { module.exports = { defaultAction: defaultAction, isAdvanced: isAdvanced }; return; }

    var END_MESSAGE = 'Bitiş tarihi başlangıçtan önce olamaz.';

    function list() { return document.getElementById('bulkRows'); }
    function form() { return document.getElementById('bulkForm'); }
    function cards() { var root = list(); return root ? Array.prototype.slice.call(root.querySelectorAll('[data-row]')) : []; }
    function maxRows() { var root = list(); return root ? parseInt(root.dataset.maxRows || '50', 10) : 50; }

    // ---- Değişiklik kartı ----

    function actionOf(card) {
        var checked = card.querySelector('[data-action]:checked');
        if (checked) return checked.value;
        return defaultAction(Array.prototype.map.call(card.querySelectorAll('[data-action]'), function (r) { return r.value; }));
    }

    function syncAction(card) {
        var action = actionOf(card);
        card.querySelectorAll('[data-for]').forEach(function (block) {
            var on = block.getAttribute('data-for').split(' ').indexOf(action) >= 0;
            block.hidden = !on;
            block.querySelectorAll('input').forEach(function (input) { input.disabled = !on; });
        });
        if (isAdvanced(action)) {
            var advanced = card.querySelector('[data-advanced]');
            if (advanced) advanced.open = true;
        }
    }

    var TARGETS = 'input[name$=".RoomIds"], input[name$=".RoomTypeIds"]';

    function roomBoxes(card) {
        return Array.prototype.slice.call(card.querySelectorAll(TARGETS));
    }

    function syncRooms(card) {
        var boxes = roomBoxes(card);
        var checked = boxes.filter(function (b) { return b.checked; });
        var all = card.querySelector('[data-room-all]');
        if (all) {
            all.checked = boxes.length > 0 && checked.length === boxes.length;
            all.indeterminate = checked.length > 0 && checked.length < boxes.length;
        }
    }

    // Bitiş alanı: ters tarih alanın altında; başlangıç seçilince boş bitiş aynı güne gelir (tek gece en kısa yol).
    function bindDates(card) {
        if (card.hasAttribute('data-dates-bound') || !window.StayDates) return;
        var start = card.querySelector('[data-start]');
        var end = card.querySelector('[data-end]');
        if (!start || !end) return;
        card.setAttribute('data-dates-bound', '');
        var dates = window.StayDates.bind(start, end, card.querySelector('[data-end-error]'), null, { sameDay: true, message: END_MESSAGE });
        start.addEventListener('change', function () {
            if (start.value && !end.value) { end.value = start.value; dates.show(); }
        });
        if (end.classList.contains('is-invalid')) dates.show();
    }

    function setupCard(card) {
        syncAction(card);
        syncRooms(card);
        bindDates(card);
    }

    function renumber() {
        cards().forEach(function (card, index) {
            card.querySelector('[data-row-number]').textContent = index + 1;
            card.querySelectorAll('[name^="rows["]').forEach(function (input) {
                input.name = input.name.replace(/^rows\[[^\]]*\]/, 'rows[' + index + ']');
            });
            card.querySelectorAll('[id]').forEach(function (el) { el.id = el.id.replace(/^r[^-]*-/, 'r' + index + '-'); });
            ['aria-describedby', 'aria-labelledby'].forEach(function (attr) {
                card.querySelectorAll('[' + attr + ']').forEach(function (el) {
                    el.setAttribute(attr, el.getAttribute(attr).replace(/^r[^-]*-/, 'r' + index + '-'));
                });
            });
        });
        var add = document.getElementById('bulkAddRow');
        if (add) add.disabled = cards().length >= maxRows();
    }

    function clearCard(card) {
        card.querySelectorAll('input[type="date"], input[type="number"], input[type="text"]').forEach(function (input) { input.value = ''; });
        card.querySelectorAll('input[type="checkbox"]:not([name$=".RoomIds"]):not([name$=".RoomTypeIds"])').forEach(function (b) { b.checked = false; });
        var first = card.querySelector('[data-action]');
        if (first) first.checked = true;
        var end = card.querySelector('[data-end]');
        if (end) { end.setCustomValidity(''); end.classList.remove('is-invalid'); end.removeAttribute('aria-invalid'); end.min = ''; }
        var error = card.querySelector('[data-end-error]');
        if (error) error.textContent = '';
        var advanced = card.querySelector('[data-advanced]');
        if (advanced) advanced.open = false;
        syncAction(card);
        syncRooms(card);
    }

    function addCard() {
        var root = list();
        var template = document.getElementById('bulkRowTemplate');
        if (!root || !template || cards().length >= maxRows()) return null;
        root.insertAdjacentHTML('beforeend', template.innerHTML.replace(/__i__/g, String(cards().length)));
        var card = cards()[cards().length - 1];
        renumber();
        setupCard(card);
        return card;
    }

    // Form olayları belgeye bir kez bağlanır: yerinde kayıttan sonra form yenilense de çalışır.
    document.addEventListener('change', function (event) {
        var card = event.target.closest && event.target.closest('#bulkRows [data-row]');
        if (!card) return;
        if (event.target.matches('[data-action]')) syncAction(card);
        else if (event.target.matches('[data-room-all]')) {
            roomBoxes(card).forEach(function (b) { b.checked = event.target.checked; });
            syncRooms(card);
        } else if (event.target.matches(TARGETS)) syncRooms(card);
    });

    document.addEventListener('click', function (event) {
        var remove = event.target.closest && event.target.closest('#bulkRows [data-remove-row]');
        if (remove) {
            var card = remove.closest('[data-row]');
            if (cards().length === 1) clearCard(card); // son kart silinmez, boşaltılır
            else { card.remove(); renumber(); }
            return;
        }
        if (event.target.closest && event.target.closest('#bulkAddRow')) {
            var added = addCard();
            if (added) {
                var first = added.querySelector('input');
                if (first) first.focus();
            }
        }
    });

    // ---- Onay özeti ----

    var confirmed = false;
    var modal = null;

    function modalInstance() {
        var el = document.getElementById('pricingConfirm');
        if (!el || !window.bootstrap) return null;
        modal = modal || window.bootstrap.Modal.getOrCreateInstance(el);
        return modal;
    }

    function append(parent, tag, text, className) {
        var el = document.createElement(tag);
        if (text != null) el.textContent = text;
        if (className) el.className = className;
        parent.appendChild(el);
        return el;
    }

    function showFieldErrors(fieldErrors) {
        (fieldErrors || []).forEach(function (item) {
            var card = cards()[item.row];
            if (!card || item.field !== 'EndDate') return;
            var end = card.querySelector('[data-end]');
            var error = card.querySelector('[data-end-error]');
            if (end) { end.classList.add('is-invalid'); end.setAttribute('aria-invalid', 'true'); }
            if (error) error.textContent = item.message;
        });
    }

    function renderSummary(data) {
        var body = document.getElementById('pricingConfirmBody');
        var ok = document.getElementById('pricingConfirmOk');
        var replace = document.getElementById('pricingConfirmReplace');
        body.textContent = '';
        if (!data.success) {
            append(body, 'p', 'Bu değişiklikler kaydedilemez. Lütfen şunları düzeltin:', 'pricing-confirm-error');
            var errors = append(body, 'ul', null, 'pricing-confirm-errors');
            (data.errors || []).forEach(function (e) { append(errors, 'li', e); });
            ok.hidden = true;
            replace.hidden = !data.needsReplaceSeasons;
            return;
        }
        var head = append(body, 'p', null, 'pricing-confirm-head');
        append(head, 'span', 'Etkilenecek: ');
        append(head, 'strong', data.headline);
        var lines = append(body, 'ul', null, 'pricing-confirm-lines');
        (data.lines || []).forEach(function (line) {
            var item = append(lines, 'li', null, 'pricing-confirm-line');
            append(item, 'div', line.title, 'pricing-confirm-title');
            append(item, 'div', line.summary, 'pricing-confirm-summary');
            (line.notes || []).forEach(function (note) { append(item, 'div', note, 'pricing-confirm-note'); });
        });
        append(body, 'p', 'Onaylarsanız hemen kaydedilir.', 'pricing-muted mb-0');
        ok.hidden = false;
        ok.disabled = false;
        replace.hidden = true;
    }

    async function preview(target) {
        var submit = document.getElementById('bulkSubmit');
        if (submit) submit.disabled = true;
        var response;
        try {
            response = await fetch(target.getAttribute('data-preview-url'), {
                method: 'POST', body: new URLSearchParams(new FormData(target)), credentials: 'same-origin', cache: 'no-store',
                headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' }
            });
        } catch (e) {
            Toast.error('Sunucuya ulaşılamadı. Bağlantınızı kontrol edip tekrar deneyin; girdiğiniz bilgiler duruyor.');
            return;
        } finally {
            if (submit) submit.disabled = false;
        }
        if (response.status === 401 || response.status === 403) { location.reload(); return; }
        var data = null;
        try { if (response.ok) data = await response.json(); } catch (e) { data = null; }
        if (!data) {
            Toast.error('Özet hazırlanamadı. Sayfayı yenileyip tekrar deneyin.');
            return;
        }
        showFieldErrors(data.fieldErrors);
        renderSummary(data);
        var instance = modalInstance();
        if (instance) instance.show();
    }

    // Belge düzeyinde dinlenir: partial-submit.js window üzerinde, yani bundan sonra dinler. Onaysız gönderim durdurulur.
    document.addEventListener('submit', function (event) {
        var target = event.target;
        if (!(target instanceof HTMLFormElement) || target.id !== 'bulkForm') return;
        if (confirmed) { confirmed = false; return; }   // onaylandı: partial-submit.js kaydeder
        event.preventDefault();
        preview(target);
    });

    document.addEventListener('click', function (event) {
        if (event.target.closest && event.target.closest('#pricingConfirmOk')) {
            var target = form();
            var instance = modalInstance();
            if (instance) instance.hide();
            if (!target) return;
            confirmed = true;
            if (typeof target.requestSubmit === 'function') target.requestSubmit();
            else target.submit();
            confirmed = false;
            return;
        }
        if (event.target.closest && event.target.closest('#pricingConfirmReplace')) {
            var replace = document.getElementById('replaceSeasons');
            if (replace) replace.checked = true;
            var advanced = document.querySelector('[data-form-advanced]');
            if (advanced) advanced.open = true;
            if (form()) preview(form());
        }
    });

    function setup() {
        cards().forEach(setupCard);
        renumber();
    }

    document.addEventListener('partial:updated', setup);
    setup();
})();

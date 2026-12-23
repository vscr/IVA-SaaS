// Günlük KBS ekranı (14.11.2026). Görünüm: Views/Admin/Reservations/KbsDaily.cshtml; kurallar sunucuda (KbsDailyBoard).
//
// - Bekleyen işler sayaçları kartları süzer (sayfa yenilenmez; adres ?filter= ile paylaşılabilir).
// - "Konaklayan ekle" tek ekleme formunu o oda kartının altına taşır; form o rezervasyona kaydeder. Kayıt partial-submit.js
//   ile yerinde yapılır: üst alan (#kbsTop) ve kart (#res-{id}) yenilenir, form açık kalır, eksik kişi kalmadıysa kapanır.
// - Pasaport okuma: okunan, kontrol gereken ve okunamayan dosyalar ayrı listelenir; "3 dosyadan 2'si okundu, 1'i okunamadı."
//   Kaydedince yalnız eklenen satırlar kalkar; kalanlar kullanıcının düzeltmeleriyle ve satır uyarısıyla ekranda kalır.
// - Sonuçlar kısa bildirimdir (wwwroot/js/toast.js); kartın kendi durumu sunucudan gelir.
// Saf yardımcılar window.KbsDaily'dedir; Node testi: node --test IVA.HotelManagement.Tests/js/admin-kbs-daily.test.js
(function (root) {
    'use strict';

    // ---- Saf yardımcılar ----

    // Sayıdan sonra iyelik eki (sunucudaki KbsText.Possessive ile aynı): 1'i, 2'si, 3'ü, 6'sı, 9'u, 10'u, 40'ı, 100'ü.
    function possessive(n) {
        n = Math.abs(n | 0);
        if (n === 0) return "'ı";
        var last = n % 10;
        if (last !== 0) return ({ 1: "'i", 5: "'i", 8: "'i", 2: "'si", 7: "'si", 3: "'ü", 4: "'ü", 6: "'sı" })[last] || "'u";
        var tens = Math.floor(n / 10) % 10;
        if (tens !== 0) return ({ 1: "'u", 3: "'u", 2: "'si", 5: "'si", 4: "'ı", 6: "'ı", 9: "'ı" })[tens] || "'i";
        if (Math.floor(n / 100) % 10 !== 0) return "'ü";
        return n % 1000000 === 0 ? "'u" : "'i";
    }

    function added(expected, registered) {
        return registered > expected
            ? registered + ' kişi eklendi (rezervasyonda ' + expected + ' kişi)'
            : expected + ' kişiden ' + registered + possessive(registered) + ' eklendi';
    }

    // Okuma sonucu: okundu (ok), kontrol gerekli (warn), okunamadı (fail).
    function classify(result) {
        if (!result || !result.success) return 'fail';
        return result.warning ? 'warn' : 'ok';
    }

    function readSummary(counts) {
        var ok = counts.ok | 0, warn = counts.warn | 0, fail = counts.fail | 0;
        var read = ok + warn, total = read + fail;
        if (!total) return '';
        if (total === 1) return fail ? 'Pasaport okunamadı.' : warn ? 'Pasaport okundu; kontrol gerektiriyor.' : 'Pasaport okundu.';
        var parts = [];
        if (read) parts.push(read + possessive(read) + ' okundu');
        if (fail) parts.push(fail + possessive(fail) + ' okunamadı');
        var text = total + ' dosyadan ' + parts.join(', ') + '.';
        if (warn) text += ' Okunanlardan ' + warn + possessive(warn) + ' kontrol gerektiriyor.';
        return text;
    }

    // Pasaport satırında kayıttan önce eksik olan alanlar (sunucu kuralı: ad, soyad, belge no, listeden ülke, doğum tarihi).
    function rowProblems(v, countryMap) {
        var missing = [];
        if (!v.first) missing.push('Ad');
        if (!v.last) missing.push('Soyad');
        if (!v.doc) missing.push('Belge No');
        if (!v.country || !(countryMap && countryMap[v.country])) missing.push('Uyruk (listeden)');
        if (!v.birth) missing.push('Doğum tarihi');
        return missing;
    }

    // Toplu ekleme yanıtını gönderilen satırlarla eşler: eklenenler kaldırılır, kalanlar hatasıyla ekranda kalır.
    function applyBatchResult(sent, response) {
        var res = response || {}, results = Array.isArray(res.results) ? res.results : null;
        var fallback = (res.errors && res.errors.length ? res.errors[0] : null) || 'Eklenemedi.';
        var out = { added: [], failed: [] };
        sent.forEach(function (item, i) {
            var r = results ? results.filter(function (x) { return x && x.index === i; })[0] : null;
            if (r && r.ok) out.added.push(item.row);
            else out.failed.push({ row: item.row, error: (r && r.error) || fallback });
        });
        return out;
    }

    function batchMessage(room, expected, registered, addedCount, failedCount, invalidCount) {
        var parts = [];
        if (addedCount > 0) parts.push('Oda ' + room + ': ' + added(expected, registered) + '.');
        else parts.push('Oda ' + room + ': konaklayan eklenmedi.');
        var left = (failedCount | 0) + (invalidCount | 0);
        if (left > 0) parts.push(left + ' satır eklenemedi; satırdaki uyarıyı düzeltip yeniden kaydedin.');
        return parts.join(' ');
    }

    root.KbsDaily = {
        possessive: possessive, added: added, classify: classify, readSummary: readSummary,
        rowProblems: rowProblems, applyBatchResult: applyBatchResult, batchMessage: batchMessage
    };

    if (typeof document === 'undefined') return;
    var page = document.getElementById('kbsPage');
    if (!page) return;

    var toast = function (type, text) {
        if (root.Toast) root.Toast.show({ type: type, text: text });
    };
    var data = {};
    try { data = JSON.parse((document.getElementById('kbsDailyData') || {}).textContent || '{}'); } catch (e) { data = {}; }
    var countryMap = data.countries || {}, prefillMap = data.prefill || {};
    var base = page.getAttribute('data-kbs-base') || location.pathname;

    function esc(s) {
        return (s == null ? '' : String(s)).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    }
    function cardEl(id) { return document.getElementById('res-' + id); }
    function slotEl(id) { return document.querySelector('[data-add-slot="' + id + '"]'); }

    // ---- Bekleyen işler: süzme ----
    function currentFilter() { return page.getAttribute('data-kbs-filter') || ''; }
    function listUrl() { return base + (currentFilter() ? '?filter=' + currentFilter() : ''); }

    function applyFilter() {
        var f = currentFilter();
        document.querySelectorAll('#kbsSections .kbs-card').forEach(function (card) {
            var flags = (card.getAttribute('data-flags') || '').split(/\s+/);
            card.hidden = !!f && flags.indexOf(f) < 0;
        });
        document.querySelectorAll('#kbsSections .kbs-section').forEach(function (section) {
            var cards = section.querySelectorAll('.kbs-card'), empty = section.querySelector('.kbs-filter-empty');
            if (empty) empty.hidden = !cards.length || Array.prototype.some.call(cards, function (c) { return !c.hidden; });
        });
        document.querySelectorAll('[data-kbs-filter-link]').forEach(function (a) {
            var key = a.getAttribute('data-kbs-filter-link');
            if (!key) return;
            var on = key === f;
            a.classList.toggle('is-active', on);
            a.setAttribute('aria-pressed', on ? 'true' : 'false');
            a.setAttribute('href', base + (on ? '' : '?filter=' + key) + '#kbsSections');
        });
        var bar = document.querySelector('[data-kbs-filter-bar]');
        if (bar) {
            bar.hidden = !f;
            var name = bar.querySelector('[data-kbs-filter-name]');
            var link = f ? document.querySelector('[data-kbs-filter-link="' + f + '"]') : null;
            if (name) name.textContent = link ? link.getAttribute('data-label') : '';
        }
        // Kayıttan sonra aynı süzgece dönülsün.
        document.querySelectorAll('#kbsPage input[name="returnUrl"]').forEach(function (input) { input.value = listUrl(); });
        if (openId && cardEl(openId) && cardEl(openId).hidden) closeAdd(false);
    }

    document.addEventListener('click', function (e) {
        var link = e.target.closest && e.target.closest('[data-kbs-filter-link]');
        if (!link || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
        e.preventDefault();
        var key = link.getAttribute('data-kbs-filter-link');
        page.setAttribute('data-kbs-filter', key && key !== currentFilter() ? key : '');
        applyFilter();
        try { history.replaceState(null, '', listUrl()); } catch (err) { /* adres değişmese de süzme çalışır */ }
        if (currentFilter()) {
            var sections = document.getElementById('kbsSections');
            if (sections) sections.scrollIntoView({ block: 'start', behavior: 'smooth' });
        }
    });

    // ---- Ekleme formu: oda kartının altında açılır ----
    var panel = document.getElementById('kbsAddPanel');
    var home = document.getElementById('kbsAddHome');
    var openId = panel && !panel.hidden ? panel.getAttribute('data-res-id') : null;
    var q = function (sel) { return panel ? panel.querySelector(sel) : null; };
    var addForm = q('.kbs-add-form');
    var resIdInput = q('.kbs-res-id');
    var tokenEl = addForm ? addForm.querySelector('input[name="__RequestVerificationToken"]') : null;
    var documentType = q('.kbs-doctype');
    var countrySearch = q('.kbs-country-search'), countryCode = q('.kbs-country-code'), countryError = q('.kbs-country-error');
    var docNumber = q('.kbs-docnumber'), firstName = q('.kbs-firstname'), lastName = q('.kbs-lastname');
    var phoneInput = addForm ? addForm.querySelector('input[name="Phone"]') : null;
    var plateInput = addForm ? addForm.querySelector('input[name="VehiclePlate"]') : null;
    var prefillNote = document.getElementById('kbsPrefillNote');
    var birthPicker = null;

    if (typeof flatpickr !== 'undefined' && panel) {
        // Doğum tarihi: takvim ya da "gg.aa.yyyy" elle (altInput); gönderilen değer Y-m-d. Mobilde yerel seçici kullanılmaz.
        var fp = flatpickr(panel.querySelectorAll('.js-birthdate'), {
            dateFormat: 'Y-m-d', altInput: true, altFormat: 'd.m.Y', allowInput: true, disableMobile: true, maxDate: 'today',
            locale: (root.flatpickr.l10ns && root.flatpickr.l10ns.tr) || { firstDayOfWeek: 1 }
        });
        birthPicker = Array.isArray(fp) ? fp[0] : fp;
    }

    function syncHeader(id) {
        var card = cardEl(id);
        if (!card || !panel) return;
        var set = function (sel, text) { var el = panel.querySelector(sel); if (el) el.textContent = text; };
        set('[data-kbs-add-room]', card.getAttribute('data-room') || '');
        set('[data-kbs-add-guest]', card.getAttribute('data-guest-name') || '');
        set('[data-kbs-add-progress]', added(+card.getAttribute('data-expected') || 0, +card.getAttribute('data-registered') || 0));
    }

    function syncCountryCode() {
        if (!countrySearch) return '';
        var code = countryMap[(countrySearch.value || '').trim()] || '';
        if (countryCode) countryCode.value = code;
        if (countryError) countryError.style.display = code || !countrySearch.value ? 'none' : 'block';
        return code;
    }

    // Belge türüne göre alan göster/gizle
    function toggle() {
        if (!documentType) return;
        var t = documentType.value;
        var isTurkish = t === '1', isPassport = t === '3', needsCountry = t === '2' || isPassport;
        panel.querySelectorAll('.kbs-foreign-field').forEach(function (el) { el.style.display = needsCountry ? '' : 'none'; });
        if (countrySearch) countrySearch.required = needsCountry;
        panel.querySelectorAll('.kbs-passport-field').forEach(function (el) {
            el.style.display = isPassport ? '' : 'none';
            var i = el.querySelector('input:not([type="hidden"])'); if (i) i.required = isPassport;
        });
        panel.querySelectorAll('.kbs-tc-field').forEach(function (el) { el.style.display = isTurkish ? '' : 'none'; });
        panel.querySelectorAll('.kbs-name-field').forEach(function (el) {
            el.style.display = isTurkish ? 'none' : '';
            var i = el.querySelector('input'); if (i) { i.required = !isTurkish; if (isTurkish) i.value = ''; }
        });
    }

    // 06.10.2026: seçili rezervasyonun kimlik no'su forma gelir. Elle yazılmış değerin üstüne yazılmaz; başka karta geçilince
    // yalnız önceki doldurmanın değerleri temizlenir.
    var prefilled = null;
    function clearPrefill() {
        if (!prefilled) return;
        if (docNumber && docNumber.value === prefilled.n) docNumber.value = '';
        if (phoneInput && prefilled.phone && phoneInput.value === prefilled.phone) phoneInput.value = '';
        if (prefilled.first && firstName.value === prefilled.first) firstName.value = '';
        if (prefilled.last && lastName.value === prefilled.last) lastName.value = '';
        prefilled = null;
    }
    function applyPrefill() {
        clearPrefill();
        var p = openId ? prefillMap[openId] : null;
        if (prefillNote) prefillNote.hidden = !p;
        if (!p || !docNumber || docNumber.value.trim()) return;
        documentType.value = String(p.t);
        toggle();
        docNumber.value = p.n;
        var parts = (p.name || '').trim().split(/\s+/), first = '', last = '';
        if (p.t !== 1 && parts.length > 1) { last = parts.pop(); first = parts.join(' '); }
        if (p.t !== 1) { firstName.value = first; lastName.value = last; }
        var filledPhone = '';
        if (phoneInput && !phoneInput.value && p.phone) { phoneInput.value = p.phone; filledPhone = p.phone; }
        prefilled = { n: p.n, phone: filledPhone, first: first, last: last };
    }

    // Kayıttan sonra form boşalır (belge türü kalır), sıradaki kişi için hazır.
    function resetForm() {
        if (!addForm) return;
        [docNumber, firstName, lastName, countrySearch, countryCode, phoneInput, plateInput].forEach(function (el) { if (el) el.value = ''; });
        if (birthPicker) birthPicker.clear();
        var tc = q('.kbs-tc-file'); if (tc) tc.value = '';
        if (countryError) countryError.style.display = 'none';
        prefilled = null;
        if (prefillNote) prefillNote.hidden = true;
        toggle();
    }

    function openAdd(id) {
        var slot = slotEl(id), card = cardEl(id);
        if (!panel || !slot || !card) return false;
        if (openId && openId !== String(id)) { clearPrefill(); }
        slot.appendChild(panel);
        panel.hidden = false;
        openId = String(id);
        panel.setAttribute('data-res-id', openId);
        if (resIdInput) resIdInput.value = openId;
        if (addForm) {
            addForm.setAttribute('data-partial-targets', '#kbsTop,#res-' + openId);
            addForm.setAttribute('data-partial-anchor', '#res-' + openId);
        }
        syncHeader(openId);
        applyPrefill();
        panel.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
        var first = documentType && documentType.value === '1' ? docNumber : (docNumber && docNumber.value ? firstName : docNumber);
        if (first) first.focus({ preventScroll: true });
        return true;
    }

    function closeAdd(focusCard) {
        if (!panel || !home) return;
        var id = openId;
        clearPrefill();
        panel.hidden = true;
        home.appendChild(panel);
        openId = null;
        var card = id ? cardEl(id) : null;
        if (focusCard !== false && card && !card.hidden) {
            var next = card.querySelector('.kbs-next .btn');
            (next || card).focus({ preventScroll: true });
        }
    }

    document.addEventListener('click', function (e) {
        var opener = e.target.closest && e.target.closest('[data-kbs-open-add]');
        if (opener && e.button === 0 && !e.metaKey && !e.ctrlKey) {
            if (openAdd(opener.getAttribute('data-kbs-open-add'))) e.preventDefault();
            return;
        }
        var closer = e.target.closest && e.target.closest('[data-kbs-close-add]');
        if (closer && panel) { e.preventDefault(); closeAdd(); }
    });

    // Toplu bildirim tüm kartları yeniler: açık form önce yerine taşınır (yenilenen bölümde kaybolmasın).
    window.addEventListener('submit', function (e) {
        var form = e.target;
        if (form && form.hasAttribute && form.hasAttribute('data-kbs-batch') && openId) closeAdd(false);
    }, true);

    if (panel && addForm) {
        if (countrySearch) countrySearch.addEventListener('input', syncCountryCode);
        documentType.addEventListener('change', toggle);
        toggle();
        if (openId) {
            addForm.setAttribute('data-partial-targets', '#kbsTop,#res-' + openId);
            addForm.setAttribute('data-partial-anchor', '#res-' + openId);
            applyPrefill();
            // Tam sayfa açılışında (?add=…#res-…) form kartıyla birlikte görünsün; çapa kaydırması her tarayıcıda olmuyor.
            var opened = cardEl(openId);
            if (opened && window.scrollY === 0 && opened.scrollIntoView) opened.scrollIntoView({ block: 'start', behavior: 'instant' });
        }

        var countBefore = null;
        addForm.addEventListener('submit', function (e) {
            if (resIdInput && openId) resIdInput.value = openId;
            var needsCountry = documentType.value === '2' || documentType.value === '3';
            if (needsCountry && !syncCountryCode()) {
                e.preventDefault();
                if (countryError) countryError.style.display = 'block';
                if (countrySearch) countrySearch.focus();
                return;
            }
            var card = openId ? cardEl(openId) : null;
            countBefore = card ? +card.getAttribute('data-registered') : null;
        });

        // Yerinde kayıttan sonra: kişi eklendiyse form boşalır; eksik kalmadıysa (ve okunan satır yoksa) kapanır.
        document.addEventListener('partial:updated', function (e) {
            if (!e.detail || e.detail.form !== addForm || !openId) return;
            var card = cardEl(openId);
            var after = card ? +card.getAttribute('data-registered') : null;
            if (after != null && countBefore != null && after > countBefore) {
                delete prefillMap[openId];
                resetForm();
                var full = card.getAttribute('data-can-add') !== '1' || after >= (+card.getAttribute('data-expected') || 0);
                if (full && !hasReviewRows()) { closeAdd(); return; }
            }
            syncHeader(openId);
            if (docNumber) docNumber.focus({ preventScroll: true });
        });
    }

    document.addEventListener('partial:updated', applyFilter);

    // Kartı ve üst alanı sunucudan yeniden çizer (pasaport satırları kaydedildikten sonra); kart ekrandaki yerinde kalır.
    function refreshCard(id) {
        return fetch(location.pathname + location.search, { credentials: 'same-origin', cache: 'no-store', headers: { 'Accept': 'text/html' } })
            .then(function (r) { return r.ok ? r.text() : Promise.reject(r.status); })
            .then(function (html) {
                var doc = new DOMParser().parseFromString(html, 'text/html');
                var current = cardEl(id), before = current ? current.getBoundingClientRect().top : null;
                ['#kbsTop', '#res-' + id].forEach(function (sel) {
                    var now = document.querySelector(sel), fresh = doc.querySelector(sel);
                    if (now && fresh) now.replaceWith(document.importNode(fresh, true));
                });
                var card = cardEl(id);
                if (card && before != null) {
                    var delta = card.getBoundingClientRect().top - before;
                    if (delta) window.scrollTo({ left: window.scrollX, top: window.scrollY + delta, behavior: 'instant' });
                }
                applyFilter();
                return card;
            })
            .catch(function () { return cardEl(id); });
    }

    // ---- TC kimlik okuma ----
    var tcFile = q('.kbs-tc-file'), tcBtn = q('.kbs-tc-btn'), tcStatus = q('.kbs-tc-status');
    if (tcBtn && tcFile) {
        tcBtn.addEventListener('click', function () {
            if (!tcFile.files || !tcFile.files.length) { tcStatus.className = 'small text-danger'; tcStatus.textContent = 'Önce dosya seçin.'; return; }
            var fd = new FormData(); fd.append('file', tcFile.files[0]); if (tokenEl) fd.append('__RequestVerificationToken', tokenEl.value);
            tcBtn.disabled = true; tcStatus.className = 'small text-muted'; tcStatus.textContent = 'Okunuyor…';
            fetch('/Admin/ReservationManagement/Guest/OcrTc', { method: 'POST', body: fd, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
                .then(function (r) { return r.json(); }).then(function (d) {
                    tcBtn.disabled = false; tcStatus.textContent = '';
                    // Numara forma yazılır; bildirimde numara tekrarlanmaz.
                    if (d && d.success && d.tcNumber) { docNumber.value = d.tcNumber; toast('success', 'TC kimlik numarası okundu; forma yazıldı.'); }
                    else toast('error', (d && d.error) ? d.error : 'TC kimlik numarası okunamadı.');
                }).catch(function () { tcBtn.disabled = false; tcStatus.textContent = ''; toast('error', 'Bağlantı hatası; kimlik okunamadı.'); });
        });
    }

    // ---- Pasaport çoklu okuma ----
    var ppFiles = q('.kbs-pp-files'), ppBtn = q('.kbs-pp-btn'), ppStatus = q('.kbs-pp-status');
    var reviewWrap = q('.kbs-review-wrap'), reviewBody = q('.kbs-review-body'), reviewSummary = q('[data-kbs-review-summary]');
    var addAllBtn = q('.kbs-addall-btn'), clearAllBtn = q('.kbs-clearall-btn'), addAllStatus = q('.kbs-addall-status');

    function hasReviewRows() { return !!(reviewBody && reviewBody.querySelector('.kbs-review-item')); }

    function updateGroups() {
        if (!reviewBody) return;
        reviewBody.querySelectorAll('.kbs-review-group').forEach(function (group) {
            var n = group.querySelectorAll('.kbs-review-item').length;
            group.hidden = n === 0;
            var count = group.querySelector('[data-count]'); if (count) count.textContent = '(' + n + ')';
        });
        if (reviewWrap) reviewWrap.hidden = !hasReviewRows();
    }

    function setRowState(card, kind, text) {
        var state = card.querySelector('.kbs-review-state');
        state.className = 'kbs-review-state is-' + kind;
        state.textContent = text;
        state.removeAttribute('title');
    }

    // Her okuma bir satır kartı; okunamayan satırın alanları boş gelir, elle doldurulabilir.
    function addRow(fileName, d) {
        var kind = classify(d);
        var card = document.createElement('div');
        card.className = 'kbs-review-item';
        card.setAttribute('data-kind', kind);
        var birth = d && d.birthDate ? String(d.birthDate).substring(0, 10) : '';
        var warnShort = '';
        if (d && d.warning) { var ix = d.warning.lastIndexOf(':'); warnShort = (ix >= 0 ? d.warning.substring(ix + 1) : d.warning).replace(/\.$/, '').trim(); }
        var state = kind === 'fail' ? '<span class="kbs-review-state is-fail">' + esc(d && d.error ? d.error : 'Okunamadı') + '</span>'
            : kind === 'warn' ? '<span class="kbs-review-state is-warn" title="' + esc(d.warning) + '">Kontrol: ' + esc(warnShort) + '</span>'
            : '<span class="kbs-review-state is-ok">Okundu</span>';
        card.innerHTML =
            '<div class="kbs-review-head">' +
                '<span class="kbs-review-file" title="' + esc(fileName) + '">' + esc(fileName) + '</span>' + state +
                '<button type="button" class="btn btn-sm btn-outline-danger ocr-remove" title="Satırı kaldır" aria-label="Satırı kaldır"><i class="bi bi-x-lg"></i></button>' +
            '</div>' +
            '<div class="kbs-review-grid">' +
                '<label>Ad<input class="form-control ocr-first" value="' + esc(d && d.firstName) + '"></label>' +
                '<label>Soyad<input class="form-control ocr-last" value="' + esc(d && d.lastName) + '"></label>' +
                '<label>Belge No<input class="form-control ocr-doc" autocomplete="off" value="' + esc(d && d.documentNumber) + '"></label>' +
                '<label>Uyruk<input class="form-control ocr-country" list="kbsCountryList" value="' + esc(d && d.countryName) + '"></label>' +
                '<label>Doğum<input type="date" class="form-control ocr-birth" value="' + esc(birth) + '"></label>' +
            '</div>';
        var list = reviewBody.querySelector('[data-group="' + kind + '"] .kbs-review-list');
        list.appendChild(card);
        card.querySelector('.ocr-remove').addEventListener('click', function () { card.remove(); updateGroups(); });
    }

    function ocrOne(file) {
        var fd = new FormData(); fd.append('file', file); if (tokenEl) fd.append('__RequestVerificationToken', tokenEl.value);
        return fetch('/Admin/ReservationManagement/Guest/OcrPassport', { method: 'POST', body: fd, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { return r.json(); }).catch(function () { return { success: false, error: 'Bağlantı hatası' }; });
    }

    if (ppBtn && ppFiles && reviewBody) {
        ppBtn.addEventListener('click', function () {
            if (!ppFiles.files || !ppFiles.files.length) { ppStatus.className = 'small text-danger'; ppStatus.textContent = 'Önce dosya seçin.'; return; }
            ppBtn.disabled = true;
            var list = Array.prototype.slice.call(ppFiles.files), i = 0, counts = { ok: 0, warn: 0, fail: 0 };
            (function next() {
                if (i >= list.length) {
                    ppBtn.disabled = false; ppStatus.textContent = ''; ppFiles.value = '';
                    var summary = readSummary(counts);
                    if (reviewSummary) reviewSummary.textContent = summary;
                    updateGroups();
                    toast(counts.fail || counts.warn ? 'warning' : 'success', summary + (counts.fail || counts.warn ? ' Satırları kontrol edip kaydedin.' : ''));
                    return;
                }
                var f = list[i]; ppStatus.className = 'small text-muted'; ppStatus.textContent = 'Okunuyor… (' + (i + 1) + '/' + list.length + ')';
                ocrOne(f).then(function (d) { counts[classify(d)]++; addRow(f.name, d); i++; next(); });
            })();
        });
    }

    if (clearAllBtn && reviewBody) {
        clearAllBtn.addEventListener('click', async function () {
            if (!hasReviewRows()) return;
            if (!await PanelDialog.confirm('Okunan tüm satırlar listeden kaldırılsın mı?', { title: 'Satırlar kaldırılsın mı?', okText: 'Kaldır', danger: true })) return;
            reviewBody.querySelectorAll('.kbs-review-item').forEach(function (el) { el.remove(); });
            if (reviewSummary) reviewSummary.textContent = '';
            if (ppFiles) ppFiles.value = ''; ppStatus.textContent = ''; addAllStatus.textContent = '';
            updateGroups();
        });
    }

    if (addAllBtn && reviewBody) {
        addAllBtn.addEventListener('click', function () {
            var resId = openId;
            if (!resId) { toast('error', 'Önce oda kartından "Konaklayan ekle"ye basın.'); return; }

            var sent = [], invalid = 0;
            reviewBody.querySelectorAll('.kbs-review-item').forEach(function (card) {
                var v = {
                    first: card.querySelector('.ocr-first').value.trim(), last: card.querySelector('.ocr-last').value.trim(),
                    doc: card.querySelector('.ocr-doc').value.trim(), country: card.querySelector('.ocr-country').value.trim(),
                    birth: card.querySelector('.ocr-birth').value
                };
                var problems = rowProblems(v, countryMap);
                if (problems.length) { invalid++; setRowState(card, 'fail', 'Eksik: ' + problems.join(', ')); return; }
                sent.push({ row: card, payload: { FirstName: v.first, LastName: v.last, DocumentNumber: v.doc, CountryCode: countryMap[v.country], BirthDate: v.birth } });
            });
            if (!sent.length) { toast('warning', 'Kaydedilecek eksiksiz satır yok; satırlardaki eksikleri tamamlayın.'); return; }

            addAllBtn.disabled = true; addAllStatus.className = 'small text-muted'; addAllStatus.textContent = 'Kaydediliyor…';
            var fd = new FormData();
            fd.append('reservationId', resId);
            fd.append('guestsJson', JSON.stringify(sent.map(function (s) { return s.payload; })));
            if (tokenEl) fd.append('__RequestVerificationToken', tokenEl.value);
            fetch('/Admin/ReservationManagement/Guest/AddBatch', { method: 'POST', body: fd, headers: { 'X-Requested-With': 'XMLHttpRequest' } })
                .then(function (r) { return r.json(); })
                .then(function (res) {
                    var outcome = applyBatchResult(sent, res);
                    outcome.added.forEach(function (row) { row.remove(); });
                    outcome.failed.forEach(function (f) { setRowState(f.row, 'fail', 'Eklenemedi: ' + f.error); });
                    updateGroups();
                    if (outcome.added.length) delete prefillMap[resId];
                    return refreshCard(resId).then(function (card) {
                        addAllBtn.disabled = false; addAllStatus.textContent = '';
                        var room = card ? card.getAttribute('data-room') : '';
                        var expected = card ? +card.getAttribute('data-expected') : 0, registered = card ? +card.getAttribute('data-registered') : 0;
                        var text = batchMessage(room, expected, registered, outcome.added.length, outcome.failed.length, invalid);
                        toast(!outcome.added.length ? 'error' : (outcome.failed.length || invalid ? 'warning' : 'success'), text);
                        if (card) syncHeader(resId);
                        var full = !card || card.getAttribute('data-can-add') !== '1' || registered >= expected;
                        if (full && !hasReviewRows()) closeAdd();
                    });
                })
                .catch(function () { addAllBtn.disabled = false; addAllStatus.textContent = ''; toast('error', 'Bağlantı hatası; satırlar kaydedilmedi, ekranda duruyor.'); });
        });
    }

    applyFilter();
})(typeof window !== 'undefined' ? window : this);

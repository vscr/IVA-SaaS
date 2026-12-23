(function (root) {
    'use strict';
    function returnUrl(id, filter) {
        if (filter === 'late') filter = 'overdue';
        var valid = ['arrivals', 'departures', 'inhouse', 'pending', 'overdue', 'upcoming'];
        return '/Admin/Dashboard?tab=today&f=' + (valid.indexOf(filter) >= 0 ? filter : 'arrivals') + '#res-' + Number(id);
    }
    function createSubmit(deps) {
        var pending = new WeakSet();
        return async function (form) {
            if (pending.has(form)) return 'busy';
            pending.add(form);
            var buttons = Array.from(form.querySelectorAll('button'));
            buttons.forEach(function (b) { b.disabled = true; });
            form.setAttribute('aria-busy', 'true');
            try {
                var response = await deps.fetch(form.action, {
                    method: 'POST', credentials: 'same-origin', body: deps.data(form),
                    headers: { 'X-Requested-With': 'XMLHttpRequest' }
                });
                if (!response.ok || response.redirected) throw new Error('İşlem yapılamadı; yetkinizi ve bağlantınızı kontrol edin.');
                var result = await response.json();
                if (!result.success) throw new Error(result.message || 'İşlem kaydedilemedi.');
                deps.notice(result.message || ('Durum güncellendi.' + (result.kbsNote || '')));
                await deps.refresh();
                // A successful form is consumed; only a newly loaded version can be submitted again.
                await deps.updated();
                return 'done';
            } catch (error) {
                pending.delete(form);
                buttons.forEach(function (b) { b.disabled = false; });
                form.removeAttribute('aria-busy');
                deps.error(error.message || 'İşlem tamamlanamadı.');
                return 'failed';
            }
        };
    }
    function setCollectMode(form, mode) {
        var full = mode === 'full';
        form.dataset.collectMode = full ? 'full' : 'partial';
        if (full) form.querySelector('[name="amountText"]').value = form.dataset.remaining;
        form.querySelectorAll('[data-collect-mode]').forEach(function (button) {
            button.setAttribute('aria-pressed', String(button.dataset.collectMode === form.dataset.collectMode));
        });
        form.querySelector('[data-full-caption]').hidden = !full;
        form.querySelector('[data-partial-caption]').hidden = full;
    }
    function setMethod(form, code) {
        form.querySelector('[name="method"]').value = code;
        form.querySelectorAll('[data-collect-method]').forEach(function (button) {
            button.setAttribute('aria-pressed', String(button.dataset.collectMethod === code));
        });
    }
    function isMenu(intent, desktop) { return intent === 'menu' && desktop; }
    function closeAndFocus(close, button) { close(); if (button && button.isConnected) button.focus({ preventScroll: true }); }
    if (typeof module === 'object' && module.exports) {
        module.exports = { returnUrl: returnUrl, createSubmit: createSubmit, setCollectMode: setCollectMode,
            setMethod: setMethod, isMenu: isMenu, closeAndFocus: closeAndFocus }; return;
    }
    var doc = root.document;
    var sheet = doc.getElementById('todayActions');
    if (!sheet || !root.bootstrap) return;
    var body = sheet.querySelector('[data-today-body]');
    var home = sheet.parentElement;
    var modal = root.bootstrap.Offcanvas.getOrCreateInstance(sheet);
    var selected = null, sequence = 0, trigger = null, dropdown = false;
    var desktop = root.matchMedia('(min-width: 768px)');
    function resetMenu() {
        sheet.classList.remove('today-dropdown');
        home.appendChild(sheet); dropdown = false;
        if (trigger) trigger.setAttribute('aria-expanded', 'false');
    }
    function close() {
        ++sequence;
        if (dropdown) { resetMenu(); closeAndFocus(function () {}, trigger); }
        else modal.hide();
    }
    function showForm() {
        if (dropdown) { resetMenu(); modal.show(); }
    }
    async function load(id, back, intent, button) {
        var seq = ++sequence;
        selected = { id: id, back: back };
        if (button && button !== trigger && trigger) trigger.setAttribute('aria-expanded', 'false');
        if (button) trigger = button;
        body.textContent = 'İşlemler yükleniyor…';
        if (isMenu(intent, desktop.matches) && trigger?.closest('.today-menu-anchor')) {
            dropdown = true;
            sheet.classList.add('today-dropdown');
            trigger.closest('.today-menu-anchor').querySelector('[data-today-menu-host]').appendChild(sheet);
            trigger.setAttribute('aria-expanded', 'true');
        } else {
            if (dropdown) resetMenu();
            modal.show();
        }
        try {
            var response = await root.fetch('/Admin/ReservationManagement/TodayActions/' + encodeURIComponent(id)
                + '?returnUrl=' + encodeURIComponent(back), { cache: 'no-store' });
            if (!response.ok || response.redirected) throw new Error('Rezervasyon işlemleri açılamadı.');
            var html = await response.text();
            if (seq !== sequence) return;
            body.innerHTML = html;
            var details = body.querySelector('[data-today-collect]');
            var primary = body.querySelector('[data-primary-collect="true"]');
            if (!dropdown && (intent === 'collect' || primary) && details) details.open = true;
            if (dropdown) {
                body.querySelector('summary, a, button')?.focus({ preventScroll: true });
                sheet.scrollIntoView({ block: 'nearest', inline: 'nearest' });
            }
        } catch (e) {
            if (seq !== sequence) return;
            root.Toast.error(e.message);
            close();
        }
    }
    var submit = createSubmit({
        fetch: function (url, options) { return root.fetch(url, options); },
        data: function (form) { return new FormData(form); },
        notice: function (message) { root.Toast.success(message); },
        error: function (message) { root.Toast.error(message); },
        refresh: function () { return root.IvaDashboard.refresh(); },
        updated: function () {
            if (!selected) return Promise.resolve();
            // Refresh can remove the old card (and the desktop menu's parent).
            resetMenu();
            return load(selected.id, selected.back, 'actions');
        }
    });
    doc.addEventListener('click', function (event) {
        var button = event.target.closest('[data-today-open]');
        if (!button || event.ctrlKey || event.metaKey || event.shiftKey) {
            if (dropdown && !sheet.contains(event.target)) close();
            return;
        }
        event.preventDefault();
        if (dropdown && button === trigger) { close(); return; }
        load(button.dataset.todayOpen, button.dataset.returnUrl || returnUrl(button.dataset.todayOpen,
            new URLSearchParams(root.location.search).get('f')), button.dataset.todayIntent || (button.hasAttribute('data-open-collect') ? 'collect' : 'actions'), button);
    });
    sheet.addEventListener('click', function (event) {
        if (event.target.closest('[data-today-close]')) { close(); return; }
        var collect = event.target.closest('[data-today-collect] > summary');
        var cancel = event.target.closest('.today-cancel > summary');
        if (dropdown && (collect || cancel)) {
            event.preventDefault(); showForm();
            (collect || cancel).parentElement.open = true;
        }
        var form = event.target.closest('form');
        var mode = event.target.closest('[data-collect-mode]');
        if (mode && form) setCollectMode(form, mode.dataset.collectMode);
        var method = event.target.closest('[data-collect-method]');
        if (method && form) setMethod(form, method.dataset.collectMethod);
        var preview = event.target.closest('[data-preview]');
        if (preview && root.IvaDashboard?.preview) {
            event.preventDefault(); event.stopPropagation();
            if (dropdown) { close(); root.IvaDashboard.preview(preview.dataset.preview, preview.href); }
            else {
                sheet.addEventListener('hidden.bs.offcanvas', function () {
                    root.IvaDashboard.preview(preview.dataset.preview, preview.href);
                }, { once: true });
                close();
            }
        }
    });
    sheet.addEventListener('input', function (event) {
        if (event.target.name === 'amountText') setCollectMode(event.target.form, 'partial');
    });
    sheet.addEventListener('change', function (event) {
        if (event.target.name === 'method') setMethod(event.target.form, event.target.value);
    });
    doc.addEventListener('keydown', function (event) {
        if (event.key === 'Escape' && dropdown) { event.preventDefault(); close(); }
    });
    sheet.addEventListener('hidden.bs.offcanvas', function () {
        ++sequence; closeAndFocus(function () {}, trigger);
    });
    desktop.addEventListener('change', function () { if (dropdown) close(); });
    sheet.addEventListener('submit', function (event) {
        if (!event.target.matches('[data-today-form]')) return;
        event.preventDefault();
        showForm(); submit(event.target);
    });
})(typeof window !== 'undefined' ? window : this);

// Shared list disclosures and narrow report tables. Existing forms keep their handlers and IDs.
(function (root) {
    'use strict';
    function visibleColumn(index, selected, mobile) { return !mobile || index === 0 || index === selected; }
    function menuId(key) { return 'list-menu-' + key; }
    function wrap(cell, doc) {
        if (cell.querySelector('[data-panel-menu]') || !cell.children.length) return;
        var menu = doc.createElement('details');
        menu.id = menuId(cell.dataset.listActions);
        menu.className = 'panel-list-menu'; menu.dataset.panelMenu = '';
        var summary = doc.createElement('summary');
        summary.textContent = '⋮'; summary.setAttribute('aria-label', 'İşlemler');
        var items = doc.createElement('div'); items.className = 'panel-list-items';
        Array.from(cell.childNodes).forEach(function (n) { items.appendChild(n); });
        menu.appendChild(summary); menu.appendChild(items); cell.appendChild(menu);
    }
    function toggleState(button, doc) {
        var checkbox = doc.getElementById(button.dataset.listToggle);
        if (!checkbox || checkbox.disabled || !checkbox.form) return false;
        checkbox.checked = !checkbox.checked; checkbox.form.requestSubmit(); return true;
    }
    if (typeof module === 'object' && module.exports) {
        module.exports = { visibleColumn: visibleColumn, menuId: menuId, wrap: wrap, toggleState: toggleState }; return;
    }
    var doc = root.document;
    if (!doc) return;
    var media = root.matchMedia('(max-width: 767px)');
    function metrics() {
        doc.querySelectorAll('[data-list-metric]').forEach(function (table) {
            var select = table.parentElement.querySelector('[data-metric-select]');
            if (!select) {
                var label = doc.createElement('label'); label.className = 'panel-metric';
                label.textContent = 'Gösterilecek bilgi ';
                select = doc.createElement('select'); select.dataset.metricSelect = ''; select.className = 'form-select';
                Array.from(table.tHead.rows[0].cells).slice(1).forEach(function (cell, i) {
                    var option = doc.createElement('option'); option.value = i + 1; option.textContent = cell.textContent;
                    select.appendChild(option);
                });
                label.appendChild(select); table.before(label);
                select.addEventListener('change', metrics);
            }
            Array.from(table.rows).forEach(function (row) {
                // Empty-state cells span the whole row.
                Array.from(row.cells).forEach(function (cell, i) {
                    cell.hidden = cell.colSpan <= 1 && !visibleColumn(i, Number(select.value || 1), media.matches);
                });
            });
        });
    }
    function init() { doc.querySelectorAll('[data-list-actions]').forEach(function (cell) { wrap(cell, doc); }); metrics(); }
    function close(except) {
        doc.querySelectorAll('[data-panel-menu][open]').forEach(function (menu) { if (menu !== except) menu.open = false; });
    }
    doc.addEventListener('click', function (event) {
        var menu = event.target.closest('[data-panel-menu]');
        close(menu);
        var edit = event.target.closest('[data-list-edit]');
        if (edit) {
            var row = edit.closest('tr'); row.dataset.editing = '';
            row.querySelector('input:not([type=hidden]):not([type=checkbox])')?.focus();
            if (menu) menu.open = false;
        }
        var toggle = event.target.closest('[data-list-toggle]');
        if (toggle) toggleState(toggle, doc);
    });
    doc.addEventListener('keydown', function (event) {
        if (event.key !== 'Escape') return;
        var menu = event.target.closest('[data-panel-menu]');
        close(); if (menu) menu.querySelector('summary').focus();
    });
    // Capture runs before keep-place restores sections on partial replacement.
    doc.addEventListener('partial:updated', init, true);
    media.addEventListener('change', metrics);
    if (doc.readyState === 'loading') doc.addEventListener('DOMContentLoaded', init); else init();
})(typeof window === 'undefined' ? globalThis : window);

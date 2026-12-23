(function (root) {
    'use strict';
    function update(form) {
        const selected = form.querySelector('input[name="provider"]:checked')?.value || 'iyzico';
        for (const group of form.querySelectorAll('[data-pos-fields]')) {
            group.hidden = group.dataset.posFields !== selected;
            for (const input of group.querySelectorAll('input,select')) input.disabled = group.hidden;
        }
    }
    function init(document) {
        const form = document.querySelector('#odeme form');
        if (form) update(form);
    }
    if (typeof module !== 'undefined' && module.exports) module.exports = { update, init };
    if (root.document) {
        root.document.addEventListener('change', e => {
            if (e.target.name === 'provider' && e.target.form) update(e.target.form);
        });
        root.document.addEventListener('partial:updated', () => init(root.document));
        if (root.document.readyState === 'loading') root.document.addEventListener('DOMContentLoaded', () => init(root.document), { once: true });
        else init(root.document);
    }
})(typeof window !== 'undefined' ? window : globalThis);

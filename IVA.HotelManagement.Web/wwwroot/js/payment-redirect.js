/* A visible submit button remains usable when JavaScript is disabled or a browser blocks navigation. */
(function (root) {
    'use strict';
    function redirect(document) {
        const form = document.querySelector('form[data-payment-redirect]');
        if (!form || form.dataset.submitted === 'true') return false;
        form.dataset.submitted = 'true';
        try { form.requestSubmit(); return true; }
        catch { delete form.dataset.submitted; return false; }
    }
    if (typeof module !== 'undefined' && module.exports) module.exports = { redirect };
    if (root.document) {
        if (root.document.readyState === 'loading')
            root.document.addEventListener('DOMContentLoaded', () => redirect(root.document), { once: true });
        else redirect(root.document);
    }
})(typeof window !== 'undefined' ? window : globalThis);

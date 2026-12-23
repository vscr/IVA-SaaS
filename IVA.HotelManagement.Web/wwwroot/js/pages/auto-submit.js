// Ortak: data-auto-submit taşıyan alan değişince formu hemen gönderir (satır içi onchange yerine; CSP satır içi olayı engeller).
// setup-upload.js ile aynı desen: form.submit() submit olayını tetiklemez ve doğrulama yapmaz; requestSubmit ikisini de yapar,
// böylece keep-place.js / partial-submit.js gibi submit dinleyicileri çalışır.
(function (root) {
    'use strict';
    function autoSubmit(target) {
        if (!target || typeof target.matches !== 'function' || !target.matches('[data-auto-submit]')) return false;
        var form = target.form;
        if (!form) return false;
        if (typeof form.requestSubmit === 'function') form.requestSubmit();
        else form.submit();
        return true;
    }
    if (typeof module === 'object' && module.exports) {
        module.exports = { autoSubmit: autoSubmit };
        return;
    }
    var doc = root.document;
    if (!doc) return;
    doc.addEventListener('change', function (event) { autoSubmit(event.target); });
})(typeof window === 'undefined' ? globalThis : window);

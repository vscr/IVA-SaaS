// Kurulum 7. adım: görsel seçilince form hemen gönderilir. form.submit() submit olayını tetiklemez; requestSubmit
// tetikler, böylece keep-place.js gönderilen kartı kaydeder ve /Setup/Step/7'ye dönüşte aynı kartı aynı yerde gösterir.
(() => {
    'use strict';
    document.addEventListener('change', event => {
        const input = event.target;
        if (!(input instanceof HTMLInputElement) || !input.matches('input[type="file"][data-auto-upload]')) return;
        const form = input.form;
        if (!form || !input.files || input.files.length === 0) return;
        if (typeof form.requestSubmit === 'function') form.requestSubmit();
        else form.submit();
    });
})();

// ===== İLETİŞİM FORMU (26.09.2026, YOL_HARITASI 2.5) =====
// Arka planda gönderir, sonucu formun içinde gösterir. JS yoksa form normal gönderilir
// (sunucu İletişim sayfasına geri döner). Hız sınırı aşılırsa sunucu 429 + JSON döner; o da gösterilir.
(function () {
    var form = document.getElementById('contactForm');
    if (!form || !window.fetch || !window.FormData) return;

    var okBox = form.querySelector('[data-contact-success]');
    var errBox = form.querySelector('[data-contact-error]');
    var submit = form.querySelector('.contact-form-submit');
    var submitLabel = submit ? submit.querySelector('span') : null;

    function show(box, text) {
        if (!box) return;
        box.textContent = text || '';
        box.hidden = !text;
    }

    function clearFieldErrors() {
        form.querySelectorAll('[data-error-for]').forEach(function (el) { el.textContent = ''; });
        form.querySelectorAll('.is-invalid').forEach(function (el) { el.classList.remove('is-invalid'); });
    }

    form.addEventListener('submit', async function (e) {
        e.preventDefault();
        clearFieldErrors();
        show(okBox, '');
        show(errBox, '');

        var originalLabel = submitLabel ? submitLabel.textContent : '';
        if (submit) submit.disabled = true;
        if (submitLabel) submitLabel.textContent = submit.dataset.sending || originalLabel;

        try {
            var resp = await fetch(form.action, {
                method: 'POST',
                headers: { 'X-Requested-With': 'XMLHttpRequest' },
                body: new FormData(form)
            });
            var data = await resp.json().catch(function () { return null; });

            if (data && data.success) {
                form.reset();
                show(okBox, data.message);
                okBox.scrollIntoView({ behavior: 'smooth', block: 'center' });
                return;
            }

            var errors = (data && data.errors) || {};
            var general = data && data.error ? data.error : '';
            Object.keys(errors).forEach(function (field) {
                var slot = form.querySelector('[data-error-for="' + field + '"]');
                var input = form.querySelector('[name="' + field + '"]');
                if (slot) slot.textContent = errors[field];
                if (input) input.classList.add('is-invalid');
            });
            if (!Object.keys(errors).length) show(errBox, general || submit.dataset.failed);
        } catch (err) {
            show(errBox, submit ? submit.dataset.failed : '');
        } finally {
            if (submit) submit.disabled = false;
            if (submitLabel) submitLabel.textContent = originalLabel;
        }
    });
})();

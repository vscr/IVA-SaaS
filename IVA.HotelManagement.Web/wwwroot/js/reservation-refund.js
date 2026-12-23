(() => {
    function parseMoney(value) {
        value = value.trim().replaceAll('₺', '').replace(/TRY/gi, '').trim();
        if (/^\d+(?:[.,]\d{1,2})?$/.test(value)) return Number(value.replace(',', '.'));
        if (/^\d{1,3}(?:\.\d{3})+(?:,\d{1,2})?$/.test(value)) return Number(value.replaceAll('.', '').replace(',', '.'));
        return NaN;
    }
    // Yerinde kayıttan sonra (partial:updated) yeni iade formları da bağlanır; bir form yalnız bir kez bağlanır.
    const bind = () => document.querySelectorAll('.refund-form:not([data-refund-bound])').forEach(form => {
        form.setAttribute('data-refund-bound', '');
        const input = form.querySelector('input[name="AmountText"]');
        const limit = form.querySelector('[data-refund-limit]');
        const full = form.querySelector('[data-refund-full]');
        const label = form.querySelector('[data-refund-label]');
        const format = value => value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
        const maximum = () => Number(form.querySelector('input[name="Scope"]:checked')?.value === 'room'
            ? form.dataset.roomMax : form.dataset.groupMax);
        function validate() {
            const amount = parseMoney(input.value), max = maximum();
            input.setCustomValidity(!Number.isFinite(amount) || amount <= 0 ? 'Geçerli bir iade tutarı girin. Örnek: 1.250,00'
                : amount > max ? 'İade tutarı seçilen kapsamın kalan payını aşamaz.' : '');
            if (label) label.textContent = Number.isFinite(amount) && amount > 0 && amount <= max
                ? format(amount) + ' ' + form.dataset.currency + ' iade et' : 'İade tutarını kontrol edin';
        }
        function showLimit() {
            const max = maximum(); form.dataset.max = String(max);
            limit.textContent = 'Seçilen kapsam için en fazla ' + format(max) + ' ' + form.dataset.currency + ' iade edilebilir.';
            validate();
        }
        form.querySelectorAll('input[name="Scope"]').forEach(radio => radio.addEventListener('change', showLimit));
        full.addEventListener('click', () => { input.value = format(maximum()); validate(); input.focus(); });
        input.addEventListener('input', validate);
        form.addEventListener('submit', event => { validate(); if (!form.reportValidity()) event.preventDefault(); });
        const details = form.closest('details');
        details?.addEventListener('toggle', () => {
            if (!details.open) return;
            input.focus({ preventScroll: true }); input.select(); form.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
        });
        showLimit();
    });
    bind();
    document.addEventListener('partial:updated', bind);
})();

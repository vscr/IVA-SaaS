// Platform > Otel > Tahsilatlar (/Platform/{id}/Billing), 15.11.2026.
// Tahsilat formu: gün yazıyla (otelin bugünü sınır), tutarın TL görünümü, "Dönem ücretinin tamamı" hızlı doldurma ve
// kaydetmeden önce tek satır özet. Ters kayıt (geri alma) formları data-confirm metniyle onay ister. Sunucu kuralların
// sahibidir; ileri tarih ve tutar burada yalnız anında uyarılır. Ortak tarih/tutar: wwwroot/js/license-dates.js.
window.PlatformBilling = (() => {
    'use strict';
    const D = window.LicenseDates;
    const FUTURE = 'İleri tarihli tahsilat kaydedilemez.';
    const METHODS = { BankTransfer: 'Havale/EFT', Cash: 'Nakit', Card: 'Kart', Other: 'Diğer' };

    function dayError(day, today) {
        return D.valid(day) && D.valid(today) && D.compare(day, today) > 0 ? FUTURE : '';
    }
    // Tutar: sunucu sıfırdan büyük ve en fazla iki ondalık ister.
    function amountHelp(text) {
        if (String(text || '').trim() === '') return { ok: false, text: 'Ondalık için nokta kullanılır (ör. 1999.95).' };
        const amount = D.parseAmount(text);
        return amount > 0 ? { ok: true, text: D.formatMoney(amount) + ' TL' } : { ok: false, text: 'Sıfırdan büyük, en fazla iki ondalık tutar girin (ör. 1999.95).' };
    }
    // "12.000,00 TL tahsilat · Havale/EFT · 15 Kasım 2026, Pazar · lisans dönemi 01.01.2027 – 31.12.2027"
    function summary(values) {
        const amount = D.parseAmount(values.amount);
        if (!(amount > 0) || !D.valid(values.day)) return '';
        const parts = [D.formatMoney(amount) + ' TL tahsilat', METHODS[values.method] || values.method, D.formatLong(values.day)];
        if (D.valid(values.periodStart) && D.valid(values.periodEnd))
            parts.push('lisans dönemi ' + D.formatShort(values.periodStart) + ' – ' + D.formatShort(values.periodEnd));
        return parts.join(' · ');
    }

    function bind(form) {
        const day = form.querySelector('#OccurredOn'), amount = form.querySelector('#Amount'), method = form.querySelector('#Method');
        const error = form.querySelector('#occurredError'), help = form.querySelector('#amountHelp'), box = form.querySelector('#collectSummary');
        const long = form.querySelector('[data-long-for="OccurredOn"]');
        const today = form.dataset.today;
        function render() {
            long.textContent = D.valid(day.value) ? D.formatLong(day.value) : 'Tarih seçin';
            const wrong = dayError(day.value, today);
            error.textContent = wrong;
            day.setCustomValidity(wrong);
            day.classList.toggle('is-invalid', !!wrong);
            const h = amountHelp(amount.value);
            help.textContent = h.text;
            help.classList.toggle('is-error', !h.ok && String(amount.value).trim() !== '');
            const text = summary({ amount: amount.value, day: day.value, method: method.value, periodStart: form.dataset.periodStart, periodEnd: form.dataset.periodEnd });
            box.hidden = !text;
            box.querySelector('span').textContent = text;
        }
        form.querySelectorAll('[data-fill-amount]').forEach(btn => btn.addEventListener('click', () => {
            amount.value = btn.dataset.fillAmount;
            render();
            amount.focus({ preventScroll: true });
        }));
        form.querySelectorAll('.date-input').forEach(wrap => wrap.addEventListener('click', e => {
            const input = wrap.querySelector('input');
            if (e.target === input) return;
            try { if (input.showPicker) input.showPicker(); } catch (err) { /* yalnız kullanıcı hareketiyle açılır */ }
            input.focus({ preventScroll: true });
        }));
        [day, amount, method].forEach(input => { input.addEventListener('input', render); input.addEventListener('change', render); });
        const submit = form.querySelector('[type="submit"]');
        form.addEventListener('submit', () => { if (submit) submit.disabled = true; });
        window.addEventListener('pageshow', () => { if (submit) submit.disabled = false; });
        render();
    }

    // Ters kayıt: geri alınamaz işlem, platformun diğer ekranları gibi tarayıcı onayıyla.
    function bindConfirms(root) {
        root.querySelectorAll('form[data-confirm]').forEach(form => form.addEventListener('submit', e => {
            if (!window.confirm(form.dataset.confirm)) e.preventDefault();
        }));
    }

    if (typeof document !== 'undefined') {
        const form = document.querySelector('[data-collect-form]');
        if (form) bind(form);
        bindConfirms(document);
    }
    return { dayError, amountHelp, summary, FUTURE };
})();

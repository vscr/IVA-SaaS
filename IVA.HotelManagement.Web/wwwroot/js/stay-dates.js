// Panel rezervasyon formları (Yeni Rezervasyon, Düzenle): ters tarih Çıkış Tarihi alanının altında anında yazılır.
// Sunucu aynı metinle reddeder (ReservationManagementController.CheckOutBeforeCheckInMessage); setCustomValidity
// tarayıcının formu göndermesini de durdurur. Giriş değişince çıkışın en erken günü ertesi güne çekilir.
//
// Kullanım: StayDates.bind(girişAlanı, çıkışAlanı, hataAlanı, onChange, seçenekler) — onChange tarih değişince çağrılır
// (ör. fiyat önerisi); dönen invalid() ters tarihi bildirir.
// Seçenekler (14.11.2026, Fiyat ve Satış Takvimi): { sameDay: true, message } — bitiş günü dahil aralıklarda aynı gün geçerlidir,
// yalnız bitiş başlangıçtan önceyse uyarılır; message sunucunun o formdaki metnidir.
window.StayDates = (() => {
    'use strict';
    const message = 'Çıkış tarihi girişten sonra olmalı.';

    const nextDay = value => {
        const next = new Date(value + 'T00:00:00Z');
        next.setUTCDate(next.getUTCDate() + 1);
        return next.toISOString().slice(0, 10);
    };

    function bind(checkIn, checkOut, error, onChange, options) {
        const sameDay = !!(options && options.sameDay);
        const wrongText = (options && options.message) || message;
        const earliest = value => sameDay ? value : nextDay(value);
        const invalid = () => !!(checkIn.value && checkOut.value && (sameDay ? checkOut.value < checkIn.value : checkOut.value <= checkIn.value));
        function show() {
            const wrong = invalid();
            const text = wrong ? wrongText : '';
            checkOut.setCustomValidity(text);
            checkOut.classList.toggle('is-invalid', wrong);
            if (wrong) checkOut.setAttribute('aria-invalid', 'true'); else checkOut.removeAttribute('aria-invalid');
            if (error) error.textContent = text;
            return wrong;
        }
        const changed = () => { if (onChange) onChange(); };

        checkOut.addEventListener('change', () => { show(); changed(); });
        checkOut.addEventListener('input', show);
        checkIn.addEventListener('change', () => {
            if (checkIn.value) {
                checkOut.min = earliest(checkIn.value);
                if (checkOut.value && checkOut.value < checkOut.min) checkOut.value = checkOut.min;
            }
            show();
            changed();
        });
        return { invalid, show };
    }

    return { bind, message };
})();

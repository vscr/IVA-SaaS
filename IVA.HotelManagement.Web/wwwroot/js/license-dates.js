// Platform lisans ve tahsilat ekranlarının ortak tarih/tutar yardımcıları (15.11.2026).
// Tarihler "yyyy-MM-dd" metni olarak işlenir (gün numarası, UTC); tarayıcının saat dilimi sonucu değiştirmez.
// Dönem sonu dahildir: 1 Ocak + 1 yıl → 31 Aralık. Uyarı/tolerans sınırları SubscriptionPolicy ile aynıdır
// (WarningStart = son − (uyarı − 1), GraceEnd = son + tolerans, ReadOnlyFrom = son + tolerans + 1); gün sayıları
// sayfadan (sunucu sabitleri) gelir, burada yazılmaz. Testler: IVA.HotelManagement.Tests/js/license-dates.test.js
window.LicenseDates = (() => {
    'use strict';
    const MONTHS = ['Ocak', 'Şubat', 'Mart', 'Nisan', 'Mayıs', 'Haziran', 'Temmuz', 'Ağustos', 'Eylül', 'Ekim', 'Kasım', 'Aralık'];
    const WEEKDAYS = ['Pazar', 'Pazartesi', 'Salı', 'Çarşamba', 'Perşembe', 'Cuma', 'Cumartesi'];
    const DAY = 86400000;
    const pad = n => String(n).padStart(2, '0');

    function parse(iso) {
        const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(iso || ''));
        if (!m) return null;
        const y = +m[1], mo = +m[2], d = +m[3];
        if (y < 1 || mo < 1 || mo > 12 || d < 1 || d > daysInMonth(y, mo)) return null;
        return { y, m: mo, d };
    }
    const valid = iso => parse(iso) !== null;
    function daysInMonth(y, m) { return new Date(Date.UTC(y, m, 0)).getUTCDate(); }
    function toDay(iso) { const p = parse(iso); return p ? Math.round(Date.UTC(p.y, p.m - 1, p.d) / DAY) : NaN; }
    function fromDay(n) {
        const date = new Date(n * DAY);
        return date.getUTCFullYear() + '-' + pad(date.getUTCMonth() + 1) + '-' + pad(date.getUTCDate());
    }
    const addDays = (iso, n) => fromDay(toDay(iso) + n);
    const compare = (a, b) => toDay(a) - toDay(b);
    const daysInclusive = (start, end) => toDay(end) - toDay(start) + 1;
    function isMonthEnd(iso) { const p = parse(iso); return !!p && p.d === daysInMonth(p.y, p.m); }

    // Ay ekler; hedef ayda o gün yoksa ayın son günü (31 Ocak + 1 ay → 28/29 Şubat).
    function addMonths(iso, months) {
        const p = parse(iso);
        const index = p.y * 12 + (p.m - 1) + months;
        const y = Math.floor(index / 12), m = index % 12 + 1;
        return y + '-' + pad(m) + '-' + pad(Math.min(p.d, daysInMonth(y, m)));
    }
    // Yenileme: mevcut (dahil) dönem sonundan ay kadar uzat. Ay sonunda biten dönem ay sonunda biter
    // (31 Ocak → 28/29 Şubat → 31 Mart), diğerleri aynı güne (15 Mart → 15 Nisan).
    function extendEnd(end, months) {
        if (!isMonthEnd(end)) return addMonths(end, months);
        const p = parse(end);
        const index = p.y * 12 + (p.m - 1) + months;
        const y = Math.floor(index / 12), m = index % 12 + 1;
        return y + '-' + pad(m) + '-' + pad(daysInMonth(y, m));
    }
    // Başlangıçtan ay kadarlık dahil dönem sonu: 1 Ocak + 12 → 31 Aralık, 15 Ocak + 1 → 14 Şubat.
    const periodEnd = (start, months) => extendEnd(addDays(start, -1), months);

    // Süre: toplam gün, tam ay ve artan gün (365 gün = 12 ay; 400 gün = 13 ay 4 gün).
    function duration(start, end) {
        const days = daysInclusive(start, end);
        let months = 0;
        while (months < 1200 && compare(periodEnd(start, months + 1), end) <= 0) months++;
        const rest = months === 0 ? days : toDay(end) - toDay(periodEnd(start, months));
        return { days, months, rest };
    }
    function durationText(start, end) {
        const d = duration(start, end);
        if (d.months === 0) return d.days + ' gün';
        return d.days + ' gün · ' + d.months + ' ay' + (d.rest ? ' ' + d.rest + ' gün' : '');
    }

    function policyDates(end, warningDays, graceDays) {
        return {
            warningStart: addDays(end, 1 - warningDays),
            graceEnd: addDays(end, graceDays),
            readOnlyFrom: addDays(end, graceDays + 1)
        };
    }

    function formatLong(iso) {
        const p = parse(iso);
        if (!p) return '';
        const weekday = new Date(Date.UTC(p.y, p.m - 1, p.d)).getUTCDay();
        return p.d + ' ' + MONTHS[p.m - 1] + ' ' + p.y + ', ' + WEEKDAYS[weekday];
    }
    function formatShort(iso) { const p = parse(iso); return p ? pad(p.d) + '.' + pad(p.m) + '.' + p.y : ''; }

    // Tutar: sunucu MoneyFormat.N2 ile aynı görünüm (12.000,00).
    function formatMoney(amount) {
        const cents = Math.round(Math.abs(amount) * 100);
        const whole = String(Math.floor(cents / 100)).replace(/\B(?=(\d{3})+(?!\d))/g, '.');
        return (amount < 0 && cents ? '-' : '') + whole + ',' + pad(cents % 100);
    }
    // Form alanı sunucuya nokta ondalıklı gider (InvariantCulture): "1999.95".
    function parseAmount(text) {
        const value = String(text == null ? '' : text).trim();
        return /^-?\d+(\.\d{1,2})?$/.test(value) ? Number(value) : NaN;
    }
    const amountValue = amount => (Math.round(amount * 100) / 100).toFixed(2);
    // Aylık karşılık: tam aylar + artan gün (ortalama ay 30,4375 gün).
    function monthlyFee(fee, start, end) {
        const d = duration(start, end);
        const months = d.months + d.rest / 30.4375;
        return months > 0 ? fee / months : NaN;
    }

    return {
        parse, valid, toDay, fromDay, addDays, compare, daysInclusive, daysInMonth, isMonthEnd, addMonths, extendEnd,
        periodEnd, duration, durationText, policyDates, formatLong, formatShort, formatMoney, parseAmount, amountValue, monthlyFee
    };
})();

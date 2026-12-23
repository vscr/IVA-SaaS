// Fiyatlar sayfası (/Admin/Prices, 23.11.2026).
//
// 1) Seçenek formu: "Daha ucuz / Daha pahalı / Aynı" + yüzde → canlı önizleme ("Bungalov, gecelik: 2.000,00 ₺ yerine
//    1.800,00 ₺") ve "Misafir görür: ..." satırı. Hesap misafir sitesindekiyle aynı (RatePlanPricing.Apply: tam liraya, yarım
//    yukarı); metinler sunucudaki _OptionFields.cshtml ve RatePlanSummary.GuestSees ile aynı. "Aynı" seçilince yüzde kutusu gizlenir.
//    "Daha ucuz/Daha pahalı" seçili ama yüzde boş ya da 0 ise önizleme "Fark yüzdesini girin" der (aynı fiyatı göstermez);
//    "Misafir görür" satırı tutarsız kalır. Kayıt bu durumda yüzde alanında hata verir (RatePlanController.ApplyDirection).
// 2) "Vazgeç" (data-close-details): açık kartı/formu kapatır.
// 3) Sezon formu: başlangıç seçilince bitişin en erken günü o gün olur.
// 4) Adres bir bölüme (#stayRules, #plan-5 ...) işaret ediyorsa o bölümü saran katlı alanlar açılır (kayıttan sonraki yönlendirme).
// Kayıtlar sayfa yenilenmeden yapılır (partial-submit.js); olaylar document'a bağlıdır, yenilenen bölümlerde de çalışır.
(function () {
    'use strict';

    var SEP = ' · ';

    function number(value) {
        var n = parseFloat(String(value == null ? '' : value).replace(',', '.'));
        return isFinite(n) ? n : 0;
    }

    // Yön + büyüklük → işaretli yüzde (RatePlanController.ApplyDirection).
    function signedPercent(direction, amount) {
        var n = Math.abs(number(amount));
        if (direction === 'cheaper') return -n;
        if (direction === 'pricier') return n;
        return 0;
    }

    // RatePlanPricing.Apply: yüzde 0 ya da tutar 0 ise aynı; değilse tam liraya, yarım sıfırdan uzağa.
    function applyPercent(price, pct) {
        price = number(price); pct = number(pct);
        if (pct === 0 || price === 0) return price;
        var raw = price * (100 + pct) / 100;
        var rounded = Math.round(Math.abs(raw) * 1e6) / 1e6;   // kayan nokta artığını at (1799.9999999 → 1800)
        return (raw < 0 ? -1 : 1) * Math.floor(rounded + 0.5);
    }

    function money(value) {
        return Number(value || 0).toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    // Yön seçili (ucuz/pahalı) ama fark girilmemiş: önizleme yüzdeyi ister.
    function needsPercent(direction, amount) {
        return (direction === 'cheaper' || direction === 'pricier') && signedPercent(direction, amount) === 0;
    }

    var ASK_PERCENT = 'Fark yüzdesini girin';

    function previewText(name, price, pct, missingPercent) {
        if (missingPercent) return ASK_PERCENT;
        price = number(price);
        if (price <= 0) return '';
        var prefix = name ? name + ', gecelik: ' : '';
        return pct === 0
            ? prefix + 'Standart fiyatla aynı, ' + money(price) + ' ₺'
            : prefix + money(price) + ' ₺ yerine ' + money(applyPercent(price, pct)) + ' ₺';
    }

    function guestText(name, price, pct, nonRefundable) {
        var title = String(name || '').trim() || 'Yeni seçenek';
        price = number(price);
        var amount = price > 0 ? ' — ' + money(applyPercent(price, pct)) + ' ₺/gece' : '';
        return title + amount + SEP + (nonRefundable ? 'ücretsiz iptal yok' : 'iptal koşulu sezona göre');
    }

    var api = {
        signedPercent: signedPercent, needsPercent: needsPercent, applyPercent: applyPercent, money: money,
        previewText: previewText, guestText: guestText
    };
    if (typeof module === 'object' && module.exports) { module.exports = api; return; }
    if (typeof document === 'undefined' || !document.addEventListener) return;
    window.PricesPage = api;

    // ---- Seçenek formu ----
    function refreshOption(form) {
        var direction = form.querySelector('input[name="priceDirection"]:checked');
        var dir = direction ? direction.value : 'same';
        var amountInput = form.elements.namedItem('AdjustmentPercent');
        var amount = amountInput ? amountInput.value : 0;
        var pct = signedPercent(dir, amount);
        var missing = needsPercent(dir, amount);
        var amountBox = form.querySelector('[data-option-amount]');
        if (amountBox) amountBox.hidden = dir === 'same';
        var preview = form.querySelector('[data-option-preview]');
        if (preview) {
            preview.textContent = previewText(preview.getAttribute('data-example-name') || '', preview.getAttribute('data-example-price'), pct, missing);
            preview.classList.toggle('is-waiting', missing);
        }
        var guest = form.querySelector('[data-option-guest-text]');
        if (guest) {
            var name = form.elements.namedItem('Name');
            var nr = form.elements.namedItem('NonRefundable');
            var price = preview && !missing ? preview.getAttribute('data-example-price') : 0;
            guest.textContent = guestText(name ? name.value : '', price, pct, !!(nr && nr.checked));
        }
    }

    function onEdit(event) {
        var target = event.target;
        var form = target && target.form;
        if (form && form.hasAttribute('data-rate-plan-form')) {
            if (target.name === 'priceDirection' && target.value !== 'same') {
                var amount = form.elements.namedItem('AdjustmentPercent');
                if (amount && event.type === 'change' && event.isTrusted) amount.focus({ preventScroll: true });
            }
            refreshOption(form);
        }
        if (target && target.matches && target.matches('[data-season-start]')) {
            var season = target.closest('form');
            var end = season && season.querySelector('[data-season-end]');
            if (end) {
                end.min = target.value || '';
                if (target.value && end.value && end.value < target.value) end.value = target.value;
            }
        }
    }
    document.addEventListener('input', onEdit);
    document.addEventListener('change', onEdit);

    // ---- Vazgeç: açık katlı alanı kapat ----
    document.addEventListener('click', function (event) {
        var button = event.target.closest && event.target.closest('[data-close-details]');
        if (!button) return;
        var details = button.closest('details');
        if (!details) return;
        details.open = false;
        var summary = details.querySelector('summary');
        if (summary) summary.focus({ preventScroll: true });
    });

    // ---- Adresin işaret ettiği bölümü saran katlı alanları aç ----
    function revealHash() {
        var id = decodeURIComponent((location.hash || '').slice(1));
        if (!id) return;
        var el = document.getElementById(id);
        if (!el || !el.closest('.prices-page')) return;
        var opened = false;
        for (var node = el; node; node = node.parentElement) {
            if (node.tagName === 'DETAILS' && !node.open && node !== el) { node.open = true; opened = true; }
        }
        if (el.tagName === 'DETAILS' && !el.open && el.classList.contains('prices-sub')) { el.open = true; opened = true; }
        if (opened) el.scrollIntoView({ block: 'start' });
    }
    window.addEventListener('hashchange', revealHash);
    revealHash();
})();

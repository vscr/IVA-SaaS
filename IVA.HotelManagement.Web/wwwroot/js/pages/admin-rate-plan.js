// Fiyat seçenekleri (14.11.2026 panel sadeleştirme #6; 23.11.2026'dan beri Fiyatlar sayfasının 3. bölümü, /Admin/Prices#secenekler).
// Form yüzdeyi işaretsiz alır: yön (priceDirection: cheaper/pricier/same) + büyüklük; işaretli yüzde signedPercent ile bulunur.
//
// 1) Canlı sonuç: plan formu doldurulurken üstteki cümle güncellenir ("Standart fiyatın %20 fazlası · İade edilmez ·
//    Kahvaltı dahil"). Sözcükler sunucudaki RatePlanSummary ile aynıdır; öğün metni seçeneğin data-meal değerinden gelir.
// 2) Rezervasyon sitelerinde satış onayı: kayıt planın sitelerdeki durumunu değiştirecekse (satışa açma, kapatma ya da
//    satıştaki planın yüzdesini değiştirme) gönderimden önce ne değişeceğini, neyin etkileneceğini ve mevcut
//    rezervasyonların değişmediğini söyleyen bir onay sorulur. Vazgeçilirse hiçbir şey gönderilmez. Kanal eşleme ve
//    gönderim kuralları sunucudadır; bu betik yalnız sorar.
// Kayıt sayfa yenilenmeden yapılır (partial-submit.js, window üzerinde dinler): bu betik document üzerinde dinlediği için
// önce çalışır; onay beklerken gönderimi durdurur, onaydan sonra aynı düğmeyle yeniden gönderir. Formlar kayıttan sonra
// yenilendiği için dinleyiciler document'a bağlıdır.
(() => {
    'use strict';

    const SEP = ' · ';

    const number = value => {
        const n = parseFloat(String(value ?? '').replace(',', '.'));
        return Number.isFinite(n) ? n : 0;
    };
    const percent = value => '%' + String(Math.round(Math.abs(value) * 100) / 100).replace('.', ',');

    const priceText = pct => pct > 0 ? `Standart fiyatın ${percent(pct)} fazlası`
        : pct < 0 ? `Standart fiyattan ${percent(pct)} ucuz`
        : 'Standart fiyatla aynı';
    const refundText = nonRefundable => nonRefundable ? 'İade edilmez' : 'İptal koşulu sezona göre';
    const headline = (pct, nonRefundable, meal) => [priceText(pct), refundText(nonRefundable), meal].filter(Boolean).join(SEP);

    const sitesLine = roomTypes => roomTypes > 0
        ? `Etkilenen: kanal yöneticisinde eşlenmiş ${roomTypes} oda tipi; bağlı bütün rezervasyon siteleri (ör. Booking.com) bu değişikliği alır.`
        : 'Kanal yöneticisi henüz bağlı değil; değişiklik bağlantı kurulunca geçerli olur.';

    // Onay özeti. s: { name, isNew, sellBefore, activeBefore, pctBefore, sellAfter, activeAfter, pctAfter, roomTypes }.
    // Sitelerdeki durum değişmiyorsa null (onay sorulmaz).
    const channelChange = s => {
        const before = !s.isNew && !!s.sellBefore && !!s.activeBefore;
        const after = !!s.sellAfter && !!s.activeAfter;
        const priceChanged = before && after && number(s.pctBefore) !== number(s.pctAfter);
        if (before === after && !priceChanged) return null;

        const name = s.name ? `"${s.name}"` : 'Bu plan';
        const lines = [];
        let title, okText;
        if (!before && after) {
            title = 'Rezervasyon sitelerinde satışa açılsın mı?';
            okText = 'Kaydet ve satışa aç';
            lines.push(`${name} rezervasyon sitelerinde ayrı bir fiyat seçeneği olarak satışa açılacak.`);
            lines.push(`Sitelerdeki fiyatı: ${priceText(number(s.pctAfter))}.`);
            lines.push(sitesLine(s.roomTypes));
            lines.push('Standart fiyat ve diğer planlar değişmez. İade koşulu sitelerdeki eşlemeden gelir.');
        } else if (before && !after) {
            title = 'Rezervasyon sitelerinde satış kapatılsın mı?';
            okText = 'Kaydet ve satışı kapat';
            const why = s.sellAfter && !s.activeAfter ? ' (plan pasife alınıyor)' : '';
            lines.push(`${name} rezervasyon sitelerinde satışa kapatılacak${why}. Sitelerden silinmez; yeniden açınca tekrar satılır.`);
            lines.push(sitesLine(s.roomTypes));
            lines.push('Standart fiyat ve diğer planlar sitelerde satılmaya devam eder.');
        } else {
            title = 'Sitelerdeki fiyat da değişsin mi?';
            okText = 'Kaydet';
            lines.push(`${name} rezervasyon sitelerinde satışta; sitelerdeki fiyatı da değişecek.`);
            lines.push(`Önce: ${priceText(number(s.pctBefore))}. Sonra: ${priceText(number(s.pctAfter))}.`);
            lines.push(sitesLine(s.roomTypes));
        }
        lines.push('Mevcut rezervasyonlar değişmez.');
        return { title, okText, message: lines.join('\n') };
    };

    // Yön + büyüklük → işaretli yüzde (sunucudaki RatePlanController.ApplyDirection ile aynı). Yön yoksa değer olduğu gibi.
    const signedPercent = (direction, amount) => {
        const n = Math.abs(number(amount));
        if (direction === 'cheaper') return -n;
        if (direction === 'pricier') return n;
        if (direction === 'same') return 0;
        return number(amount);
    };

    window.RatePlanPage = { priceText, refundText, headline, channelChange, signedPercent };

    if (typeof document === 'undefined' || !document.addEventListener) return;

    const isPlanForm = form => form instanceof HTMLFormElement && form.hasAttribute('data-rate-plan-form');
    const field = (form, name) => form.elements.namedItem(name);
    // Gizli alan (ör. satırdaki anahtarın taşıdığı IsActive) "true" değeriyle işaretli sayılır.
    const checked = (form, name) => {
        const el = field(form, name);
        if (!el) return false;
        return el.type === 'hidden' ? el.value === 'true' : !!el.checked;
    };
    const directionOf = form => form.querySelector('input[name="priceDirection"]:checked')?.value || '';
    const pctOf = form => signedPercent(directionOf(form), field(form, 'AdjustmentPercent')?.value);

    const mealOf = form => {
        const select = field(form, 'BoardType');
        const option = select && select.selectedOptions ? select.selectedOptions[0] : null;
        return option ? option.getAttribute('data-meal') || '' : '';
    };

    const stateOf = form => {
        const page = form.closest('[data-channel-room-types]');
        return {
            name: (field(form, 'Name')?.value || form.getAttribute('data-plan-name') || '').trim(),
            isNew: form.getAttribute('data-new-plan') === 'true',
            sellBefore: form.getAttribute('data-sell-initial') === 'true',
            activeBefore: form.getAttribute('data-active-initial') === 'true',
            pctBefore: form.getAttribute('data-pct-initial'),
            sellAfter: checked(form, 'SellOnChannels'),
            activeAfter: checked(form, 'IsActive'),
            pctAfter: pctOf(form),
            roomTypes: number(page?.getAttribute('data-channel-room-types'))
        };
    };

    const refresh = form => {
        const preview = form.querySelector('[data-rate-plan-preview]');
        if (preview) preview.textContent = headline(pctOf(form), checked(form, 'NonRefundable'), mealOf(form));
        const badge = form.querySelector('[data-channel-badge]');
        if (badge) {
            const on = checked(form, 'SellOnChannels') && checked(form, 'IsActive');
            badge.textContent = on ? 'Açık' : 'Kapalı';
            badge.classList.toggle('confirmed', on);
            badge.classList.toggle('pending', !on);
        }
    };

    const onEdit = event => {
        const target = event.target;
        const form = target && target.form;
        if (!form || !isPlanForm(form)) return;
        // Düzeltilen alanın hata işareti kalkar; metin sunucunun bir sonraki yanıtına kadar altında kalır.
        if (target.classList && target.classList.contains('is-invalid')) {
            target.classList.remove('is-invalid');
            target.removeAttribute('aria-invalid');
        }
        refresh(form);
    };
    document.addEventListener('input', onEdit);
    document.addEventListener('change', onEdit);

    document.addEventListener('submit', event => {
        const form = event.target;
        if (!isPlanForm(form) || event.defaultPrevented) return;
        const submitter = event.submitter && event.submitter.form === form ? event.submitter : null;
        if (submitter && submitter.hasAttribute('formaction')) return; // Sil: kendi onayı var (data-confirm).
        if (form.__ratePlanConfirmed) { form.__ratePlanConfirmed = false; return; }

        const change = channelChange(stateOf(form));
        if (!change) return;
        event.preventDefault();
        event.stopImmediatePropagation();

        const ask = window.PanelDialog
            ? window.PanelDialog.confirm(change.message, { title: change.title, okText: change.okText, cancelText: 'Vazgeç', danger: false })
            : Promise.resolve(window.confirm(change.title + '\n\n' + change.message));
        ask.then(ok => {
            if (!ok) return;
            form.__ratePlanConfirmed = true;
            if (typeof form.requestSubmit === 'function') form.requestSubmit(submitter || undefined);
            else { form.__ratePlanConfirmed = false; form.submit(); }
        });
    });
})();

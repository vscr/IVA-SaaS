// Fiyat seçenekleri — formun 1. adımı "Ne sunuyorsunuz?" kartları (22.11.2026 hazır örnekler; 23.11.2026 Fiyatlar sayfası).
//
// Kart yalnız formu doldurur, KAYDETMEZ. Örnekler mevcut seçenek modelinin alanlarıdır: yön (priceDirection) + yüzde, iade
// edilmez, öğün ve ad. Ad yalnız boşsa ya da başka bir örneğin adıysa değişir (sahibin yazdığı ad korunur). Yeni seçenekte
// "Rezervasyon sitelerinde sat" KAPALI kalır; kayıtlı seçenekte sitelerdeki satışa dokunulmaz. "Kahvaltılı" ve "Yarım pansiyon"
// yüzdeyi boş bırakır (sahibi girer, yer tutucu örnek gösterir). "Kendim ayarlayayım" hiçbir alanı değiştirmez. Uzun konaklama
// örneği yok: seçenekte en az gece alanı yoktur. Doldurduktan sonra input/change olayı gönderilir: canlı önizleme güncellenir.
(() => {
    'use strict';

    const PRESETS = {
        nonrefundable: { Name: 'İade edilmez', direction: 'cheaper', AdjustmentPercent: '10', NonRefundable: true, BoardType: '', focus: 'AdjustmentPercent' },
        breakfast: { Name: 'Kahvaltılı', direction: 'pricier', AdjustmentPercent: '', NonRefundable: false, BoardType: 'BedAndBreakfast',
            placeholder: 'Ör. 15', focus: 'AdjustmentPercent' },
        halfboard: { Name: 'Yarım pansiyon', direction: 'pricier', AdjustmentPercent: '', NonRefundable: false, BoardType: 'HalfBoard',
            placeholder: 'Ör. 30', focus: 'AdjustmentPercent' },
        custom: { focus: 'Name' }
    };
    const presetNames = Object.values(PRESETS).map(p => p.Name).filter(Boolean);

    // form: elements.namedItem(name) veren nesne (tarayıcıda HTMLFormElement). isNew: yeni seçenek formu.
    // Dönen değer odaklanacak alan (yoksa null).
    const apply = (form, key, isNew) => {
        const preset = PRESETS[key];
        if (!preset || !form || !form.elements) return null;
        const field = name => form.elements.namedItem(name);
        if (key === 'custom') return field(preset.focus);
        const set = (name, value) => { const el = field(name); if (el) el.value = value; };
        const check = (name, on) => { const el = field(name); if (el) el.checked = on; };

        const name = field('Name');
        if (name && (!String(name.value || '').trim() || presetNames.includes(String(name.value).trim()))) name.value = preset.Name;
        const directions = field('priceDirection');
        if (directions) {
            const list = typeof directions.length === 'number' ? Array.from(directions) : [directions];
            list.forEach(radio => { radio.checked = radio.value === preset.direction; });
        }
        set('AdjustmentPercent', preset.AdjustmentPercent);
        set('BoardType', preset.BoardType);
        check('NonRefundable', preset.NonRefundable);
        if (isNew) check('SellOnChannels', false);   // sitelerde satış her zaman sahibin kararı
        const pct = field('AdjustmentPercent');
        if (pct && 'placeholder' in pct) pct.placeholder = preset.placeholder || '10';
        return field(preset.focus);
    };

    const api = { PRESETS, apply };
    if (typeof module === 'object' && module.exports) { module.exports = api; return; }
    if (typeof document === 'undefined' || !document.addEventListener) return;

    document.addEventListener('change', event => {
        const radio = event.target;
        if (!radio || !radio.matches || !radio.matches('input[data-rate-plan-preset]') || !radio.form) return;
        const form = radio.form;
        const focus = apply(form, radio.getAttribute('data-rate-plan-preset'), form.getAttribute('data-new-plan') === 'true');
        // Canlı önizleme ve rozet (admin-prices.js, admin-rate-plan.js) güncellensin.
        ['AdjustmentPercent', 'BoardType', 'NonRefundable', 'SellOnChannels', 'Name'].forEach(name => {
            const el = form.elements.namedItem(name);
            if (el && el.dispatchEvent) el.dispatchEvent(new Event(name === 'AdjustmentPercent' || name === 'Name' ? 'input' : 'change', { bubbles: true }));
        });
        const direction = form.querySelector('input[name="priceDirection"]:checked');
        if (direction) direction.dispatchEvent(new Event('change', { bubbles: true }));
        if (focus && typeof focus.focus === 'function') focus.focus({ preventScroll: true });
    });
})();

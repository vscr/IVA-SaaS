// Otel paneli: kayıttan sonra bölüme dönüş ve satır vurgusu (13.11.2026). _AdminLayout'ta partial-submit.js'ten sonra
// yüklenir. Sonuç mesajının kendisi yalnız kısa bildirimdir (wwwroot/js/toast.js); bu dosya mesaj göstermez.
//
// 1) Bölüm kimliği: [data-flash-section] işaretli bir bölümdeki POST formu gönderilirken gizli "_section" alanı
//    eklenir. Sunucu (AdminFlashSectionFilter) aynı sayfaya dönerken adrese #bölüm ekler.
// 2) Satır vurgusu: bir listedeki satıra dönülen kayıtlarda (#satır parçası) satır kısa süre vurgulanır.
// Kaydırma yeri ile açık collapse/<details> durumunu yalnız keep-place.js korur (22.11.2026: buradaki ikinci geri
// yükleme kaldırıldı; load + 50 ms'de keep-place ile yarışıp sayfayı başka yere atıyordu).
(() => {
    'use strict';

    // ---- 1) Bölüm kimliği ----
    window.addEventListener('submit', event => {
        const form = event.target;
        if (!(form instanceof HTMLFormElement)) return;
        if ((form.getAttribute('method') || 'get').toLowerCase() !== 'post') return;
        const section = form.closest('[data-flash-section][id]');
        if (!section) return;
        let field = form.querySelector('input[type="hidden"][name="_section"]');
        if (!field) {
            field = document.createElement('input');
            field.type = 'hidden';
            field.name = '_section';
            form.append(field);
        }
        field.value = section.getAttribute('data-flash-section') || section.getAttribute('id');
    }, true);

    // ---- 2) Satır vurgusu ----
    const highlightRow = () => {
        if (!location.hash || location.hash.length < 2) return;
        let row = null;
        try { row = document.getElementById(decodeURIComponent(location.hash.slice(1))); } catch { return; }
        if (!row || !(row.tagName === 'TR' || row.hasAttribute('data-flash-row'))) return;
        row.classList.add('flash-highlight');
        setTimeout(() => row.classList.remove('flash-highlight'), 4000);
    };

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', highlightRow, { once: true });
    else highlightRow();

    // Kısmi kayıttan sonra: içinde gönderilen form bulunan açık Bootstrap modalı kapatılır, artık kalmış perde temizlenir.
    document.addEventListener('partial:updated', event => {
        const form = event.detail?.form;
        const modal = form?.isConnected ? form.closest('.modal.show') : null;
        if (modal && window.bootstrap?.Modal) window.bootstrap.Modal.getOrCreateInstance(modal).hide();
        if (!document.querySelector('.modal.show')) {
            document.querySelectorAll('.modal-backdrop').forEach(el => el.remove());
            document.body.classList.remove('modal-open');
            document.body.style.removeProperty('overflow');
            document.body.style.removeProperty('padding-right');
        }
    });
})();

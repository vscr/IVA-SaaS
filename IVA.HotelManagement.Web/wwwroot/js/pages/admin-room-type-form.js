// Oda tipi formu: alttaki Kaydet çubuğunda seçili oda sayısı. Sunucu ilk metni aynı kuralla yazar
// (Views/Admin/RoomType/Edit.cshtml); betik yalnız işaret değişince metni günceller, formu değiştirmez.
(function (root) {
    'use strict';
    function summary(count, applyAll) {
        var text = count > 0 ? count + ' oda seçili' : 'Oda seçilmedi';
        if (applyAll && count > 0) text += ' · kapasite ve özellikler hepsine uygulanacak';
        return text;
    }
    if (typeof module === 'object' && module.exports) { module.exports = { summary: summary }; return; }
    var doc = root.document;
    if (!doc) return;
    function init() {
        var form = doc.querySelector('[data-rty-form]');
        var out = form && form.querySelector('[data-rty-count]');
        if (!out) return;
        form.addEventListener('change', function (event) {
            var target = event.target;
            if (target.name !== 'RoomIds' && target.name !== 'applyToAll') return;
            var all = form.querySelector('input[name=applyToAll]');
            out.textContent = summary(form.querySelectorAll('input[name=RoomIds]:checked').length, !!(all && all.checked));
        });
    }
    if (doc.readyState === 'loading') doc.addEventListener('DOMContentLoaded', init); else init();
})(typeof window === 'undefined' ? globalThis : window);

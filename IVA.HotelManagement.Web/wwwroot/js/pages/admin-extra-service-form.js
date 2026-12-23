// Yeni Ek Hizmet: oda listesi yalnız "Seçtiğim odalar" işaretliyken görünür (JS yoksa liste hep açık kalır).
// Bir oda kutusu işaretlenince "Seçtiğim odalar" kendiliğinden seçilir.
(() => {
    'use strict';
    const group = document.querySelector('[data-offer-rooms]');
    if (!group) return;
    const selected = document.getElementById('esOfferSelected');
    const list = document.getElementById('esOfferList');
    if (!selected || !list) return;

    const sync = () => { list.hidden = !selected.checked; };
    group.addEventListener('change', event => {
        if (event.target instanceof HTMLInputElement && event.target.type === 'checkbox' && event.target.checked)
            selected.checked = true;
        sync();
    });
    sync();
})();

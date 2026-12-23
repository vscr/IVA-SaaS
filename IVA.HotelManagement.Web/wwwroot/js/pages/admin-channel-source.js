// Kanal kaynağı: açık kayıt varsa onay kutusunu göster ve zorunlu yap. Asıl kontrol sunucudadır.
(function () {
    'use strict';

    const form = document.getElementById('channelSourceForm');
    if (!form) return;
    const warning = document.getElementById('sourceWarning');
    const count = document.getElementById('sourceWarningCount');
    const confirmBox = document.getElementById('confirmRecords');
    const submit = document.getElementById('sourceSubmit');

    const sync = () => {
        const selected = form.querySelector('input[name="source"]:checked');
        const changed = !!selected && selected.value !== form.dataset.current;
        const leftBehind = changed ? Number(selected.dataset.leftBehind || 0) : 0;
        warning.hidden = leftBehind === 0;
        count.textContent = String(leftBehind);
        confirmBox.required = leftBehind > 0;
        if (leftBehind === 0) confirmBox.checked = false;
        submit.disabled = !changed;
    };

    form.addEventListener('change', sync);
    sync();
})();

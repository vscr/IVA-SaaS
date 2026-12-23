// ===== IVA — Admin/Channex (Kanal Yönetimi) sayfa scripti — Heritage admin-channex.js uyarlaması =====
// Heritage'daki oda eşleştirme, komisyon payı ve olanak şablonu bölümleri hedefte yok (oda tipleri içerik
// senkronuyla oluşturulur); onaylar tarayıcı onayıyla (admin-dialog.js yok).
(function () {
    'use strict';

    // ── Gelişmiş bölüm ya da kurulum adımı: adres #advanced / #step-N ise açık gelsin (Oda tipleri sayfası #step-2'ye bağlar) ──
    if (location.hash === '#advanced' || /^#step-[1-4]$/.test(location.hash)) {
        const bodyId = location.hash.slice(1) + '-body';
        const body = document.getElementById(bodyId);
        const button = document.querySelector(`[data-bs-target="#${bodyId}"]`);
        if (body && !body.classList.contains('show')) {
            body.classList.add('show');
            if (button) {
                button.classList.remove('collapsed');
                button.setAttribute('aria-expanded', 'true');
            }
        }
    }

    // ── Çift tıklamayı önle: gönderilen formun butonlarını kilitle (onay reddedildiyse kilitleme) ──
    document.querySelectorAll('.chx-page form').forEach(form => {
        form.addEventListener('submit', event => {
            if (event.defaultPrevented) return;
            const buttons = Array.from(form.querySelectorAll('button[type="submit"], button:not([type])'));
            if (form.id) buttons.push(...document.querySelectorAll(`button[type="submit"][form="${form.id}"]`));
            // Gönderen düğmenin formaction'ı (ör. Test bağlantı) kilitlemeden önce okunmuş olur.
            setTimeout(() => buttons.forEach(button => { button.disabled = true; }), 0);
        });
    });
})();

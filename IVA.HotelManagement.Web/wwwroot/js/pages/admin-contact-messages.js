(function () {
    'use strict';
    const dialog = document.getElementById('contactMessageDialog');
    if (!dialog) return;
    const status = dialog.querySelector('[data-message-status]');
    const details = dialog.querySelector('[data-message-details]');
    let generation = 0;
    let opener;
    dialog.querySelectorAll('[data-message-close]').forEach(button => button.addEventListener('click', () => dialog.close()));
    dialog.addEventListener('close', () => { generation++; opener?.focus(); });

    function updateCounts(snapshot) {
        if (!snapshot) return;
        const count = document.querySelector('[data-contact-count]');
        if (count) { count.textContent = snapshot.unread; count.hidden = snapshot.unread === 0; }
        const summary = document.querySelector('[data-contact-unread]');
        if (summary) summary.textContent = snapshot.unread + ' okunmamış.';
    }
    document.addEventListener('admin-inbox', e => {
        updateCounts(e.detail?.snapshot);
        // Sayfa açıkken yeni mesaj gelirse listeyi zorla yenilemek yerine bir düğme çıkar.
        if (e.detail?.newMessage) { const notice = document.getElementById('contactNewNotice'); if (notice) notice.hidden = false; }
    });
    document.querySelector('[data-contact-reload]')?.addEventListener('click', () => location.reload());

    document.querySelectorAll('[data-message-view]').forEach(button => button.addEventListener('click', async () => {
        opener = button;
        const current = ++generation;
        const id = button.dataset.messageView;
        status.textContent = 'Mesaj yükleniyor…';
        details.hidden = true;
        dialog.showModal();
        try {
            const response = await fetch('/Admin/ContactMessage/Details/' + id, { cache: 'no-store' });
            if (!response.ok || response.redirected) throw new Error();
            const message = await response.json();
            if (current !== generation || !dialog.open) return;
            dialog.querySelector('[data-message-name]').textContent = message.name;
            dialog.querySelector('[data-message-info]').textContent = [message.email, message.phone, message.language,
                new Date(message.createdAt).toLocaleString('tr-TR')].filter(Boolean).join(' · ');
            dialog.querySelector('[data-message-body]').textContent = message.message;
            details.hidden = false;
            status.textContent = '';
            // İçerik görünür olduktan sonra işaretle; kapanmış veya yüklenememiş mesaj okunmuş sayılmaz.
            await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
            if (current !== generation || !dialog.open || dialog.dataset.canEdit !== 'true') return;
            try {
                const token = document.querySelector('#contactMessageToken input').value;
                const saved = await fetch('/Admin/ContactMessage/MarkRead/' + id, {
                    method: 'POST', headers: { RequestVerificationToken: token }
                });
                if (!saved.ok || saved.redirected) throw new Error();
                const result = await saved.json();
                if (!result.success) throw new Error();
                // Sunucunun mutlak sayısı kullanılır; tekrar açma sayıyı bir daha azaltmaz.
                updateCounts(result.snapshot);
                document.dispatchEvent(new CustomEvent('admin-inbox-refresh', { detail: result }));
                const row = document.getElementById('msg-' + id);
                row?.querySelector('[data-message-new]')?.remove();
                if (row) {
                    row.style.opacity = '0.75'; row.style.borderLeft = '';
                    const form = row.querySelector('form[action*="/SetRead/"]');
                    if (form) {
                        form.querySelector('[name="isRead"]').value = 'false';
                        const submit = form.querySelector('button');
                        submit.textContent = 'Okunmadı'; submit.title = 'Okunmadı işaretle';
                    }
                }
                // Okunmamış filtresinde satır, açık modalın odağını bozmamak için yenilemeye kadar kalır.
                // Sonuçlar kısa bildirimdir (wwwroot/js/toast.js; açık pencerenin üstünde görünür).
                if (current === generation) Toast.success('Mesaj okundu olarak işaretlendi.');
            } catch {
                if (current === generation) Toast.warning('Mesaj açıldı ancak okundu bilgisi kaydedilemedi. Yeniden açarak deneyin.');
            }
        } catch {
            if (current === generation) { status.textContent = ''; Toast.error('Mesaj yüklenemedi. Yeniden deneyin.'); }
        }
    }));
})();

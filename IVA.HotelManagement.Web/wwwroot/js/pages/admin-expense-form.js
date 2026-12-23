// Gider formu (Yeni Gider / Gider Düzenle): form içinden kategori ekleme (14.11.2026).
// Views/Admin/Expenses/_CategoryField.cshtml. Ad kutusunun "name"i yoktur, gider formuyla gönderilmez; Ekle (ya da Enter)
// yalnız /Admin/Expense/AddCategory'ye gider (formdaki antiforgery alanıyla). Sayfa yenilenmez: girilen tarih, tutar ve
// açıklama yerinde kalır; yeni kategori listeye eklenip seçilir. Hata ad kutusunun altında yazılır.
(() => {
    'use strict';
    const box = document.getElementById('expenseCategoryAdd');
    const select = document.getElementById('ExpenseCategoryId');
    if (!box || !select || !window.fetch) return;

    const toggle = document.getElementById('expenseCategoryToggle');
    const input = document.getElementById('expenseCategoryName');
    const button = document.getElementById('expenseCategoryAddButton');
    const error = document.getElementById('expenseCategoryAddError');
    const form = select.closest('form');
    let busy = false;

    const showError = text => {
        error.textContent = text;
        error.hidden = !text;
        input.classList.toggle('is-invalid', !!text);
        if (text) input.setAttribute('aria-invalid', 'true'); else input.removeAttribute('aria-invalid');
    };

    const open = on => {
        box.hidden = !on;
        if (toggle) {
            toggle.hidden = false;
            toggle.setAttribute('aria-expanded', on ? 'true' : 'false');
        }
        if (on) input.focus();
        else showError('');
    };

    toggle?.addEventListener('click', () => open(box.hidden));

    const added = category => {
        // "Henüz kategori yok" seçeneği artık "-- Seçin --" olur (Yeni Gider'de boş seçenek kalır).
        const placeholder = select.querySelector('option[value=""]');
        if (placeholder) placeholder.textContent = '-- Seçin --';
        const option = new Option(category.name, String(category.id), true, true);
        select.add(option);
        select.value = String(category.id);
        select.classList.remove('is-invalid');
        select.removeAttribute('aria-invalid');
        document.getElementById('expenseCategoryError')?.remove();
        document.getElementById('expenseCategoryEmptyHint')?.remove();
        select.dispatchEvent(new Event('change', { bubbles: true }));
        input.value = '';
        open(false);
        select.focus();
        if (window.Toast) window.Toast.show({ type: 'success', text: category.message });
    };

    const add = async () => {
        if (busy) return;
        const name = input.value.trim();
        if (!name) { showError('Kategori adı zorunludur.'); input.focus(); return; }
        showError('');
        const body = new URLSearchParams();
        body.append('name', name);
        const token = form?.querySelector('input[name="__RequestVerificationToken"]')?.value;
        if (token) body.append('__RequestVerificationToken', token);

        busy = true;
        button.disabled = true;
        try {
            let response;
            try {
                response = await fetch(box.getAttribute('data-url'), {
                    method: 'POST', body: body, credentials: 'same-origin', cache: 'no-store',
                    headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' }
                });
            } catch {
                showError('Sunucuya ulaşılamadı. Bağlantınızı kontrol edip tekrar deneyin; girdiğiniz bilgiler duruyor.');
                return;
            }
            const type = response.headers.get('content-type') || '';
            const data = type.includes('application/json') ? await response.json().catch(() => null) : null;
            if (data && data.ok) { added(data); return; }
            if (data && data.error) { showError(data.error); input.focus(); return; }
            // Yetki yok ya da oturum düştü: sunucu erişim/giriş sayfasına yönlendirdi.
            if (response.redirected || response.status === 401 || response.status === 403)
                showError('Kategori eklemeye yetkiniz yok ya da oturumunuz kapanmış. Sayfayı yenileyip tekrar deneyin.');
            else
                showError('Kategori eklenemedi. Sayfayı yenileyip tekrar deneyin.');
        } finally {
            busy = false;
            button.disabled = false;
        }
    };

    button.addEventListener('click', add);
    // Enter gider formunu göndermesin, kategoriyi eklesin.
    input.addEventListener('keydown', event => {
        if (event.key === 'Enter') { event.preventDefault(); add(); }
        else if (event.key === 'Escape' && toggle) { event.preventDefault(); open(false); toggle.focus(); }
    });
    input.addEventListener('input', () => { if (!error.hidden) showError(''); });
})();

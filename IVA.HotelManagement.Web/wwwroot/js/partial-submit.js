// Kısmi form gönderimi (progressive enhancement; JS kapalıyken formlar eskisi gibi tam sayfa çalışır).
//
// Kullanım:
//   <form method="post" action="..." data-partial-submit data-partial-targets="#bolum,#ozet">
//
// - Form normal yoldan doğrulanır (HTML required vb.); onay pencereleri (onclick="return confirm(...)" ya da
//   submit dinleyicisinde preventDefault) atlanmaz: bu modül window üzerinde, yani en son dinler ve iptal
//   edilmiş gönderime dokunmaz.
// - İstek fetch ile gider (aynı origin çerezi, formdaki antiforgery alanı, X-Requested-With). Sunucu her zamanki
//   gibi yönlendirir ya da sayfayı yeniden çizer; yeni uç nokta gerekmez.
// - Dönen HTML aynı sayfaysa (data-partial-page anahtarı, yoksa yol eşitliği) yalnız hedef öğeler değiştirilir;
//   ilk hedefin ekrandaki konumu korunur. Yeni sayfada olmayan hedef kaldırılır, yalnız yeni sayfada olan hedef
//   kardeşlerinin yanına eklenir. Değişiklikten sonra document üzerinde 'partial:updated' olayı yayınlanır.
//   data-partial-targets yazılmazsa formu içeren en yakın kimlikli öğe yenilenir; boş yazılırsa (="") hiçbir öğe
//   değişmez, yalnız sonuç bildirimi gösterilir.
// - Sonuç mesajı yalnız kısa bildirimdir (13.11.2026, wwwroot/js/toast.js): dönen sayfanın bildirim bloğu
//   ([data-toast-data], Views/Shared/_Toasts.cshtml) okunur ve Toast ile gösterilir; sayfaya mesaj kutusu eklenmez.
// - data-partial-anchor="#bolum": ekrandaki yeri korunan öğe (yoksa ilk hedef).
// - Yerinde kayıttan sonra formda kalan şifre alanları boşaltılır (tam yüklemedeki gibi).
// - İstek X-Partial-Submit başlığı taşır: JSON dönen eski AJAX dalları bu isteği normal form gönderimi sayar.
// - Başka sayfaya yönlendirildiyse o sayfaya gidilir (sonuç bildirimi yeni sayfada gösterilir); oturum düştüyse
//   (401/403) sayfa yenilenir ve sunucu giriş ekranına yönlendirir; ağ ya da sunucu hatasında kullanıcı kapatana
//   kadar duran bir hata bildirimi gösterilir, girilenler formda kalır.
(() => {
    'use strict';
    if (!window.fetch || !window.DOMParser || !window.FormData || !window.URLSearchParams) return;

    const busy = new WeakSet();
    const submitSelector = 'button:not([type]), button[type="submit"], input[type="submit"], input[type="image"]';

    const pageKey = doc => doc.querySelector('[data-partial-page]')?.getAttribute('data-partial-page') || null;

    const isSamePage = (doc, response) => {
        const current = pageKey(document), next = pageKey(doc);
        if (current || next) return !!current && current === next;
        return new URL(response.url || location.href, location.href).pathname === location.pathname;
    };

    const targetsOf = form => {
        if (form.hasAttribute('data-partial-targets'))
            return form.getAttribute('data-partial-targets').split(',').map(s => s.trim()).filter(Boolean);
        const own = form.parentElement?.closest('[id]');
        return own ? ['#' + CSS.escape(own.id)] : [];
    };

    const query = (root, selector) => { try { return root.querySelector(selector); } catch { return null; } };

    const toast = (type, text) => {
        if (window.Toast) window.Toast.show({ type, text });
        else alert(text); // toast.js yüklenemediyse sonuç yine de kaybolmasın
    };

    // Yeni sayfada beliren hedef (ör. koşullu bölüm), kimliği bu sayfada da bulunan bir kardeşinin yanına eklenir.
    const insertNew = fresh => {
        for (let prev = fresh.previousElementSibling; prev; prev = prev.previousElementSibling) {
            const anchor = prev.id && document.getElementById(prev.id);
            if (anchor) { const node = document.importNode(fresh, true); anchor.after(node); return node; }
        }
        for (let next = fresh.nextElementSibling; next; next = next.nextElementSibling) {
            const anchor = next.id && document.getElementById(next.id);
            if (anchor) { const node = document.importNode(fresh, true); anchor.before(node); return node; }
        }
        return null;
    };

    const setBusy = (form, on, saved) => {
        const buttons = [...form.querySelectorAll(submitSelector)];
        if (on) {
            form.setAttribute('aria-busy', 'true');
            buttons.forEach(b => { saved.set(b, b.disabled); b.disabled = true; });
        } else {
            form.removeAttribute('aria-busy');
            buttons.forEach(b => { if (saved.has(b)) b.disabled = saved.get(b); });
        }
    };

    // Odaktaki öğe değişen bölümdeyse yeni karşılığına taşınır (kimlikle ya da aynı formun aynı sıradaki düğmesiyle).
    const rememberFocus = (form, submitter) => {
        const active = document.activeElement;
        const action = form.getAttribute('action');
        const buttons = [...form.querySelectorAll(submitSelector)];
        const index = submitter ? buttons.indexOf(submitter) : -1;
        return () => {
            if (active && active !== document.body && active.isConnected) return;
            if (active?.id) {
                const same = document.getElementById(active.id);
                if (same) { same.focus({ preventScroll: true }); return; }
            }
            if (action && index >= 0) {
                const twin = [...document.querySelectorAll('form')].find(f => f.getAttribute('action') === action);
                const button = twin && [...twin.querySelectorAll(submitSelector)][index];
                if (button && !button.disabled) button.focus({ preventScroll: true });
            }
        };
    };

    const apply = (doc, form, submitter) => {
        const selectors = targetsOf(form);
        const anchorSelector = form.getAttribute('data-partial-anchor') || selectors[0];
        const primary = anchorSelector ? query(document, anchorSelector) : null;
        const before = primary ? primary.getBoundingClientRect().top : null;
        const restoreFocus = rememberFocus(form, submitter);

        const changed = [];
        for (const selector of selectors) {
            const current = query(document, selector);
            const fresh = query(doc, selector);
            if (current && fresh) {
                const node = document.importNode(fresh, true);
                current.replaceWith(node);
                changed.push(node);
            } else if (current) {
                current.remove();
            } else if (fresh) {
                const node = insertNew(fresh);
                if (node) changed.push(node);
            }
        }
        if (doc.title) document.title = doc.title;
        // Form yerinde kaldıysa şifre alanları tam yüklemedeki gibi boş kalır.
        if (form.isConnected) form.querySelectorAll('input[type="password"]').forEach(input => { input.value = ''; });

        if (before !== null) {
            const now = query(document, anchorSelector);
            if (now) {
                const delta = now.getBoundingClientRect().top - before;
                // Anında: panelde html { scroll-behavior: smooth } var; dengeleme kayma gibi görünmemeli.
                if (delta) window.scrollTo({ left: window.scrollX, top: window.scrollY + delta, behavior: 'instant' });
            }
        }
        restoreFocus();

        // Sonuç: dönen sayfanın bildirim bloğu kısa bildirim olarak gösterilir (sayfaya mesaj kutusu eklenmez).
        window.Toast?.fromDocument(doc);

        document.dispatchEvent(new CustomEvent('partial:updated', { detail: { form: form, elements: changed } }));
    };

    const send = async (form, submitter) => {
        const url = submitter && submitter.hasAttribute('formaction') ? submitter.formAction : form.action;
        const data = new FormData(form);
        if (submitter && submitter.name) data.append(submitter.name, submitter.value);
        const body = (form.enctype || '').toLowerCase() === 'multipart/form-data' ? data : new URLSearchParams(data);

        const saved = new Map();
        busy.add(form);
        setBusy(form, true, saved);
        let done = false;
        try {
            let response;
            try {
                response = await fetch(url, {
                    method: 'POST', body: body, credentials: 'same-origin', cache: 'no-store', redirect: 'follow',
                    headers: { 'X-Requested-With': 'XMLHttpRequest', 'X-Partial-Submit': '1', 'Accept': 'text/html' }
                });
            } catch {
                toast('error', 'Sunucuya ulaşılamadı. Bağlantınızı kontrol edip tekrar deneyin; girdiğiniz bilgiler duruyor.');
                return;
            }

            // Oturum düştü: sayfa yenilenir, sunucu giriş ekranına yönlendirir (tam gönderimdeki gibi işlem yapılmamıştır).
            if (response.status === 401 || response.status === 403) { done = true; location.reload(); return; }
            if (!response.ok) {
                toast('error', 'İşlem tamamlanamadı (HTTP ' + response.status + '). Sayfayı yenileyip tekrar deneyin.');
                return;
            }

            const finalUrl = new URL(response.url || url, location.href);
            if (finalUrl.origin !== location.origin) { done = true; location.assign(finalUrl.href); return; }

            const type = response.headers.get('content-type') || '';
            const html = type.includes('text/html') ? await response.text() : null;
            const doc = html !== null ? new DOMParser().parseFromString(html, 'text/html') : null;

            if (doc && isSamePage(doc, response)) {
                done = true;
                apply(doc, form, submitter);
                // Form değişen hedeflerin dışındaysa yerinde kalır; düğmeleri yeniden açılır.
                if (form.isConnected) setBusy(form, false, saved);
                return;
            }
            // Başka bir sayfaya (GET) yönlendirildi: o sayfaya gidilir. Sonuç mesajı bu istekte okundu (TempData bir kez
            // gösterilir); yeni sayfa açılınca gösterilsin diye bildirimler taşınır.
            if (response.redirected) {
                done = true;
                if (doc) window.Toast?.defer(window.Toast.read(doc));
                location.assign(finalUrl.href);
                return;
            }
            // Sunucu POST yanıtında başka bir sayfa çizdi: tam gönderimde görülecek sayfa aynen gösterilir (bildirimleri
            // yeni belgenin toast.js'i gösterir).
            if (html !== null) { done = true; document.open(); document.write(html); document.close(); return; }
            toast('error', 'Beklenmeyen bir yanıt alındı. Sayfayı yenileyip kontrol edin.');
        } finally {
            busy.delete(form);
            // Başka sayfaya geçilirken düğmeler kapalı kalır (çift gönderim olmaz).
            if (!done) setBusy(form, false, saved);
        }
    };

    // window üzerinde dinlenir: form ve document üzerindeki onay dinleyicileri önce çalışır.
    window.addEventListener('submit', event => {
        const form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-partial-submit')) return;
        if (event.defaultPrevented) return;
        const submitter = event.submitter || null;
        const method = ((submitter && submitter.getAttribute('formmethod')) || form.getAttribute('method') || 'get').toLowerCase();
        const target = (submitter && submitter.getAttribute('formtarget')) || form.getAttribute('target');
        if (method !== 'post' || (target && target !== '_self')) return;
        event.preventDefault();
        if (busy.has(form)) return;
        send(form, submitter);
    });
})();

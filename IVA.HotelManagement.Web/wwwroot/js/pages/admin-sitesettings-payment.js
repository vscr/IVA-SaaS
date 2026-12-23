// ===== IVA — Ödeme Yöntemleri (/Admin/PaymentMethods) — 16.11.2026, Sanal POS tasarımı §2 =====
// Her yöntem kartı kendi formuyla sayfa yenilenmeden kaydedilir; sunucu X-Requested-With isteğine sayfanın güncel
// durumunu JSON olarak döner (SiteSettingsController.PaymentResultAsync → PaymentMethodsState) ve ekran o durumdan yeniden
// çizilir: özet şeridi, kart çipleri, aç/kapa anahtarları, süre aşımı satırları. Sayfa yerinden kaymaz; sonuç kısa
// bildirimdir (wwwroot/js/toast.js). Havale ve otelde ödeme anahtarı değişince kart hemen kaydedilir. IBAN yazarken
// dörderli gruplanır. POS anahtarları bu sayfada yoktur (yalnız platform girer); otel sahibi kartla ödemeyi duraklatır.
(function () {
    'use strict';

    // ── Saf yardımcılar (DOM'suz; IVA.HotelManagement.Tests/js/admin-sitesettings-payment.test.js) ──

    // Harf ve rakam dışını atar, büyük harfe çevirir, dörderli gruplar. TR IBAN'ı 26 karakterle sınırlanır.
    function formatIban(value) {
        let raw = String(value || '').toUpperCase().replace(/[^A-Z0-9]/g, '');
        if (raw.startsWith('TR')) raw = raw.slice(0, 26);
        else raw = raw.slice(0, 34);
        return raw.replace(/(.{4})(?=.)/g, '$1 ');
    }

    // Biçim denetimi (sunucu ayrıca sağlama hanesini denetler): TR + 24 rakam.
    function isTurkishIban(value) {
        return /^TR\d{24}$/.test(String(value || '').toUpperCase().replace(/[^A-Z0-9]/g, ''));
    }

    // İmlecin önündeki harf/rakam sayısı biçimlemeden sonra aynı kalsın diye yeni konum.
    function caretAfterFormat(formatted, significantBefore) {
        if (significantBefore <= 0) return 0;
        let seen = 0;
        for (let i = 0; i < formatted.length; i++) {
            if (formatted[i] !== ' ') seen++;
            if (seen === significantBefore) return i + 1;
        }
        return formatted.length;
    }

    const CARD_STATUS = {
        on: { cls: 'success', icon: 'bi-check-circle-fill', text: 'Açık · misafirler rezervasyonda ve ödeme bağlantısıyla kartla ödeyebilir' },
        paused: { cls: 'neutral', icon: 'bi-pause-circle', text: 'Duraklatıldı · yeni kart ödemesi alınmıyor; alınmış ödemelerin iadesi çalışır' },
        waiting: { cls: 'warning', icon: 'bi-exclamation-triangle-fill', text: 'Hazır değil · POS bilgileriniz girilene kadar misafire kart seçeneği gösterilmiyor' },
        off: { cls: 'neutral', icon: 'bi-pause-circle', text: 'Kapalı · misafire kart seçeneği gösterilmiyor' }
    };

    function cardState(state) {
        if (state.onlineEnabled) return 'on';
        if (!state.granted) return 'off';
        return state.cardPaused ? 'paused' : 'waiting';
    }

    // Sunucunun durumundan ekranın ne göstereceği (PaymentMethodsState ile aynı kurallar).
    function view(state) {
        const s = state || {};
        const card = cardState(s);
        const anyTimeout = !!(s.onlineEnabled || s.bankOffered || s.westernUnion);
        return {
            summary: { card: !!s.onlineEnabled, bank: !!s.bankOffered, hotel: !!s.payAtHotel, wu: !!s.westernUnion },
            none: !(s.onlineEnabled || s.bankOffered || s.payAtHotel || s.westernUnion),
            chips: {
                card: s.onlineEnabled ? 'on' : card === 'waiting' ? 'waiting' : 'off',
                bank: s.bankOffered ? 'on' : 'off',
                hotel: s.payAtHotel ? 'on' : 'off',
                wu: s.westernUnion ? 'on' : 'off'
            },
            switches: { bank: !!s.bankOffered, hotel: !!s.payAtHotel },
            card: Object.assign({ state: card }, CARD_STATUS[card]),
            pause: { value: s.cardPaused ? 'true' : 'false', label: s.cardPaused ? 'Kartla ödemeyi yeniden aç' : 'Kartla ödemeyi duraklat' },
            timeouts: { card: !!s.onlineEnabled, bank: !!s.bankOffered, wu: !!s.westernUnion, none: !anyTimeout }
        };
    }

    const api = { formatIban, isTurkishIban, caretAfterFormat, view };
    if (typeof module === 'object' && module.exports) module.exports = api;
    if (typeof document === 'undefined') return;

    // ── Sayfa ──
    const root = document.getElementById('paymentSettings');
    const stateEl = document.getElementById('paymentStateJson');
    if (!root || !stateEl) return;

    let state = JSON.parse(stateEl.textContent);

    const CHIP = {
        on: { cls: 'pay-chip-success', text: 'Açık' },
        waiting: { cls: 'pay-chip-warning', text: 'Hazır değil' },
        off: { cls: 'pay-chip-neutral', text: 'Kapalı' }
    };

    function render() {
        const v = view(state);
        Object.keys(v.summary).forEach(key => {
            const chip = root.querySelector('[data-pay-summary="' + key + '"]');
            if (chip) chip.hidden = !v.summary[key];
        });
        const none = root.querySelector('[data-pay-none]');
        if (none) none.hidden = !v.none;

        Object.keys(v.chips).forEach(key => {
            const chip = root.querySelector('[data-pay-chip="' + key + '"]');
            if (!chip) return;
            const c = CHIP[v.chips[key]];
            chip.className = 'pay-chip ' + c.cls;
            chip.textContent = c.text;
        });
        Object.keys(v.switches).forEach(key => {
            const input = root.querySelector('[data-pay-switch="' + key + '"]');
            if (input) input.checked = v.switches[key];
        });

        const status = root.querySelector('[data-pay-status]');
        if (status) {
            status.className = 'pay-status pay-status-' + v.card.cls;
            status.querySelector('i').className = 'bi ' + v.card.icon;
            status.querySelector('span').textContent = v.card.text;
        }
        const pauseValue = root.querySelector('[data-pay-pause-value]');
        if (pauseValue) pauseValue.value = v.pause.value;
        const pauseLabel = root.querySelector('[data-pay-pause-label]');
        if (pauseLabel && !pauseLabel.dataset.busy) pauseLabel.textContent = v.pause.label;

        ['card', 'bank', 'wu'].forEach(key => {
            const row = root.querySelector('[data-pay-timeout="' + key + '"]');
            if (row) row.hidden = !v.timeouts[key];
        });
        const timeoutNone = root.querySelector('[data-pay-timeout-none]');
        if (timeoutNone) timeoutNone.hidden = !v.timeouts.none;
        const timeoutSave = root.querySelector('[data-pay-timeout-save]');
        if (timeoutSave) timeoutSave.hidden = false;
    }

    // ── Bildirim: panelin ortak kısa bildirimi (sunucu 'error' dışında success/warning döner) ──
    function toast(level, message) {
        window.Toast.show({ type: level === 'success' || level === 'warning' || level === 'info' ? level : 'error', text: message });
    }

    function setBusy(btn, busy) {
        if (!btn) return;
        if (busy) {
            btn.dataset.busy = '1';
            btn.dataset.label = btn.textContent;
            btn.disabled = true;
            btn.innerHTML = '<span class="spinner-border spinner-border-sm me-2" aria-hidden="true"></span>Kaydediliyor…';
        } else {
            delete btn.dataset.busy;
            btn.disabled = false;
            btn.textContent = btn.dataset.label || 'Kaydet';
        }
    }

    // ── Gönderim (sayfa yenilenmez, yerinden kaymaz) ──
    async function send(form, btn) {
        const switchBox = form.querySelector('[data-pay-autosubmit]');
        const switchWrap = switchBox && switchBox.closest('.pay-switch');
        setBusy(btn, true);
        if (switchWrap) switchWrap.classList.add('is-busy');
        try {
            const res = await fetch(form.action, {
                method: 'POST',
                body: new FormData(form),
                headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' },
                credentials: 'same-origin'
            });
            const type = res.headers.get('content-type') || '';
            if (!res.ok || type.indexOf('application/json') === -1) throw new Error('HTTP ' + res.status);
            const data = await res.json();
            if (data.payment) state = data.payment;
            toast(data.level, data.message);
            if (data.ok) form.querySelectorAll('input[type="password"]').forEach(input => { input.value = ''; });
            return data.ok;
        } catch (e) {
            toast('error', 'Kaydedilemedi. Oturumunuzun açık olduğunu ve bağlantıyı kontrol edip yeniden deneyin.');
            return false;
        } finally {
            setBusy(btn, false);
            if (switchWrap) switchWrap.classList.remove('is-busy');
            render(); // başarısız kayıtta anahtar sunucunun durumuna geri döner
        }
    }

    root.querySelectorAll('form[data-pay-form]').forEach(form => {
        form.addEventListener('submit', e => {
            e.preventDefault();
            send(form, e.submitter || form.querySelector('[type="submit"]'));
        });
        // Anahtar tek dokunuşla kaydeder (havale, otelde ödeme). Gizli kalan "Kaydet" düğmesi meşgul gösterilmez.
        form.querySelectorAll('[data-pay-autosubmit]').forEach(input => {
            input.addEventListener('change', () => send(form, null));
        });
    });

    // ── IBAN: yazarken dörderli gruplama, "Misafirin göreceği" önizlemesi ──
    root.querySelectorAll('[data-iban-input]').forEach(input => {
        input.addEventListener('input', () => {
            const caret = input.selectionStart == null ? input.value.length : input.selectionStart;
            const significant = input.value.slice(0, caret).replace(/[^A-Za-z0-9]/g, '').length;
            const formatted = formatIban(input.value);
            if (formatted !== input.value) {
                input.value = formatted;
                const pos = caretAfterFormat(formatted, significant);
                try { input.setSelectionRange(pos, pos); } catch (e) { /* bazı giriş türleri seçim desteklemez */ }
            }
            // Geçerlilik sunucuda denetlenir (TR + 24 rakam, sağlama hanesi); hata kısa bildirimle döner.
        });
    });

    root.querySelectorAll('[data-pay-preview-source]').forEach(input => {
        const target = root.querySelector('[data-pay-preview="' + input.dataset.payPreviewSource + '"]');
        if (!target) return;
        const update = () => { target.textContent = input.value.trim() || '—'; };
        input.addEventListener('input', update);
    });

    render();
})();

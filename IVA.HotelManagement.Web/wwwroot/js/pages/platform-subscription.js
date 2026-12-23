// Platform > Otel > Lisans (/Platform/{id}/Subscription), 15.11.2026.
// Dönem düzenleyici: tarih yazıyla, hızlı yenileme (+1/3/6 ay, +1 yıl dönem SONUNU uzatır), canlı özet (süre, uyarı,
// tolerans, ileri başlangıç), ücretin TL görünümü ve aylık karşılığı, durum kartları, hazır notlar ve Önce/Sonra özeti.
// Kurallar ve gün sayıları sunucudan gelir (form data-warning-days/data-grace-days = SubscriptionPolicy); doğrulamanın
// sahibi sunucudur, burada yalnız anında uyarı verilir. Askı/iptale geçiş kaydedilmeden önce onay sorulur.
// Ortak tarih yardımcıları: wwwroot/js/license-dates.js (window.LicenseDates). Testler: Tests/js/platform-subscription.test.js
window.PlatformSubscription = (() => {
    'use strict';
    const D = window.LicenseDates;
    const STATE_NAMES = { Active: 'Aktif', Suspended: 'Askıda', Cancelled: 'İptal' };
    const END_BEFORE_START = 'Dönem sonu başlangıçtan önce olamaz.';

    const periodText = (start, end) => D.formatShort(start) + ' – ' + D.formatShort(end);
    const money = value => D.formatMoney(value) + ' TL';

    // Canlı özet: { error, items: [{ tone, icon, text }] }. values: { start, end, state, today }, policy: { warningDays, graceDays }.
    function summarize(values, policy) {
        const { start, end, state, today } = values;
        if (!D.valid(start) || !D.valid(end)) return { error: '', items: [] };
        if (D.compare(end, start) < 0) return { error: END_BEFORE_START, items: [] };
        const dates = D.policyDates(end, policy.warningDays, policy.graceDays);
        const warningStart = D.compare(dates.warningStart, start) < 0 ? start : dates.warningStart;
        const items = [{ tone: '', icon: 'bi-calendar-range', text: 'Süre: ' + D.durationText(start, end) + ' (' + periodText(start, end) + ', başlangıç ve son gün dahil).' }];
        if (D.valid(today) && D.compare(start, today) > 0)
            items.push({ tone: 'warn', icon: 'bi-lock', text: 'Dönem ' + D.formatLong(start) + ' günü başlar; o güne kadar panel salt okunur.' });
        items.push({ tone: '', icon: 'bi-bell', text: 'Yenileme uyarısı ' + D.formatLong(warningStart) + ' günü başlar (son ' + policy.warningDays + ' gün).' });
        items.push({ tone: '', icon: 'bi-hourglass', text: policy.graceDays + ' gün tolerans ' + D.formatLong(dates.graceEnd) + ' günü biter; ' + D.formatShort(dates.readOnlyFrom) + ' itibarıyla panel salt okunur.' });
        if (D.valid(today) && D.compare(today, dates.graceEnd) > 0)
            items.push({ tone: 'danger', icon: 'bi-exclamation-octagon', text: 'Bu dönemin toleransı bugün itibarıyla bitmiş; kayıttan sonra panel salt okunur olur. Dönem sonunu uzatın.' });
        else if (D.valid(today) && D.compare(today, end) > 0)
            items.push({ tone: 'warn', icon: 'bi-exclamation-triangle', text: 'Dönem sonu geçmiş; kayıttan sonra lisans tolerans süresinde olur.' });
        if (state === 'Suspended' || state === 'Cancelled')
            items.push({ tone: 'danger', icon: 'bi-pause-circle', text: 'Durum ' + STATE_NAMES[state] + ': tarihlerden bağımsız olarak panel kayıttan hemen sonra salt okunur.' });
        return { error: '', items };
    }

    // Ücret yardımı: "1.999,95 TL · aylık ≈ 166,66 TL".
    function feeHelp(feeText, start, end) {
        if (String(feeText || '').trim() === '') return { ok: false, text: 'Ondalık için nokta kullanılır (ör. 1999.95). Bu bir tahsilat değildir.' };
        const fee = D.parseAmount(feeText);
        if (!(fee >= 0)) return { ok: false, text: 'Geçerli tutar girin: negatif olamaz, en fazla iki ondalık (ör. 1999.95).' };
        let text = money(fee);
        if (D.valid(start) && D.valid(end) && D.compare(end, start) >= 0 && D.daysInclusive(start, end) >= 28 && fee > 0)
            text += ' · aylık ≈ ' + money(D.monthlyFee(fee, start, end));
        return { ok: true, text };
    }

    // Önce/Sonra: yalnız değişen alanlar. before null ise ilk lisans.
    function diffRows(before, after) {
        const rows = [];
        const has = before && D.valid(before.start);
        const afterPeriod = D.valid(after.start) && D.valid(after.end) ? periodText(after.start, after.end) : '—';
        const afterFee = D.parseAmount(after.fee);
        if (!has || before.start !== after.start || before.end !== after.end)
            rows.push({ field: 'Dönem', from: has ? periodText(before.start, before.end) : '—', to: afterPeriod });
        if (!has || D.parseAmount(before.fee) !== afterFee)
            rows.push({ field: 'Ücret', from: has ? money(D.parseAmount(before.fee)) : '—', to: afterFee >= 0 ? money(afterFee) : '—' });
        if (!has || before.state !== after.state)
            rows.push({ field: 'Durum', from: has ? STATE_NAMES[before.state] || before.state : '—', to: STATE_NAMES[after.state] || after.state });
        return rows;
    }

    // Seçilen durumun sonucu: düğme metni, uyarı ve onay sorusu (yalnız askıya/iptale GEÇİŞTE).
    function stateIntent(currentState, selected) {
        if (selected !== 'Suspended' && selected !== 'Cancelled')
            return { danger: false, button: 'Lisansı kaydet', warning: null, confirm: null };
        const entering = currentState !== selected;
        const suspend = selected === 'Suspended';
        const rest = "Rapor/dışa aktarım, misafir sitesi, mevcut rezervasyonlar ve ödeme callback'leri açık kalır.";
        return {
            danger: entering,
            button: entering ? (suspend ? 'Askıya al ve kaydet' : 'İptal et ve kaydet') : 'Lisansı kaydet',
            warning: {
                title: entering ? (suspend ? 'Lisans askıya alınacak.' : 'Lisans iptal edilecek.') : (suspend ? 'Lisans askıda kalır.' : 'Lisans iptal durumunda kalır.'),
                text: 'Panel kayıttan hemen sonra salt okunur olur. ' + rest
            },
            confirm: entering ? (suspend
                ? 'Lisans askıya alınacak ve otel paneli hemen salt okunur olacak. Devam edilsin mi?'
                : 'Lisans iptal edilecek ve otel paneli hemen salt okunur olacak. Devam edilsin mi?') : null
        };
    }

    // Hazır not: boşsa yazar, varsa sonuna ekler, aynısı zaten yazılıysa dokunmaz; 500 karakteri aşmaz.
    function appendReason(text, chip, max) {
        const current = String(text || '');
        const trimmed = current.trim();
        if (!trimmed) return chip;
        if (trimmed.toLocaleLowerCase('tr').includes(chip.toLocaleLowerCase('tr'))) return current;
        const next = trimmed + (/[.;,:]$/.test(trimmed) ? ' ' : '; ') + chip;
        return next.length > (max || 500) ? current : next;
    }

    // Hızlı dönem: +ay dönem sonunu uzatır; sonu yoksa başlangıçtan (o da yoksa bugünden) başlatır.
    function extend(values, months) {
        if (D.valid(values.end)) return { start: values.start, end: D.extendEnd(values.end, months) };
        const start = D.valid(values.start) ? values.start : values.today;
        return { start, end: D.periodEnd(start, months) };
    }
    function startToday(values) {
        const end = D.valid(values.end) && D.compare(values.end, values.today) >= 0 ? values.end : D.periodEnd(values.today, 12);
        return { start: values.today, end };
    }

    function bind(form) {
        const $ = sel => form.querySelector(sel);
        const startInput = $('#PeriodStart'), endInput = $('#PeriodEnd'), feeInput = $('#Fee'), reason = $('#Reason');
        const submit = $('#licenseSubmit'), error = $('#periodError'), summary = $('#periodSummary'), fee = $('#feeHelp');
        const warning = $('#stateWarning'), diff = $('#licenseDiff'), reset = $('[data-reset]');
        const policy = { warningDays: Number(form.dataset.warningDays), graceDays: Number(form.dataset.graceDays) };
        const today = form.dataset.today;
        const before = form.dataset.currentStart ? { start: form.dataset.currentStart, end: form.dataset.currentEnd, fee: form.dataset.currentFee, state: form.dataset.currentState } : null;
        const initial = { start: startInput.value, end: endInput.value };
        const state = () => { const checked = form.querySelector('input[name="State"]:checked'); return checked ? checked.value : 'Active'; };
        const values = () => ({ start: startInput.value, end: endInput.value, fee: feeInput.value, state: state(), today });
        let intent = stateIntent(before && before.state, state());

        function long(input) {
            const target = form.querySelector('[data-long-for="' + input.id + '"]');
            if (target) target.textContent = D.valid(input.value) ? D.formatLong(input.value) : 'Tarih seçin';
        }
        function render() {
            const v = values();
            long(startInput); long(endInput);
            const s = summarize(v, policy);
            error.textContent = s.error;
            endInput.setCustomValidity(s.error);
            endInput.classList.toggle('is-invalid', !!s.error);
            if (s.error) endInput.setAttribute('aria-invalid', 'true'); else endInput.removeAttribute('aria-invalid');
            summary.replaceChildren(...(s.items.length ? s.items : [{ tone: 'muted', icon: 'bi-info-circle', text: s.error ? 'Tarihleri düzeltince özet görünür.' : 'Tarihleri seçince süre, uyarı ve tolerans günleri burada görünür.' }]).map(item => {
                const li = document.createElement('li');
                if (item.tone) li.className = item.tone;
                const i = document.createElement('i'); i.className = 'bi ' + item.icon; i.setAttribute('aria-hidden', 'true');
                li.append(i, document.createTextNode(item.text));
                return li;
            }));
            const f = feeHelp(v.fee, v.start, v.end);
            fee.textContent = f.text;
            fee.classList.toggle('is-error', !f.ok && String(v.fee).trim() !== '');

            intent = stateIntent(before && before.state, v.state);
            submit.textContent = intent.button;
            submit.classList.toggle('btn-primary', !intent.danger);
            submit.classList.toggle('btn-danger-solid', intent.danger);
            warning.hidden = !intent.warning;
            if (intent.warning) {
                warning.querySelector('[data-state-warning-title]').textContent = intent.warning.title;
                warning.querySelector('[data-state-warning-text]').textContent = intent.warning.text;
            }

            const rows = diffRows(before, v);
            const body = diff.querySelector('tbody');
            body.replaceChildren(...(rows.length ? rows.map(r => {
                const tr = document.createElement('tr');
                const th = document.createElement('th'); th.scope = 'row'; th.textContent = r.field;
                const from = document.createElement('td'); from.className = 'from'; from.textContent = r.from;
                const to = document.createElement('td'); to.className = 'to'; to.textContent = r.to;
                tr.append(th, from, to);
                return tr;
            }) : [(() => {
                const tr = document.createElement('tr');
                const td = document.createElement('td'); td.colSpan = 3; td.className = 'none';
                td.textContent = 'Dönem, ücret ve durum değişmiyor; yalnız not kaydedilir.';
                tr.append(td); return tr;
            })()]));
            diff.classList.toggle('is-empty', !rows.length);
            diff.hidden = !before && !v.start && !v.end && !String(v.fee).trim();
            reset.hidden = v.start === initial.start && v.end === initial.end;
        }
        function setDates(next) {
            startInput.value = next.start || '';
            endInput.value = next.end || '';
            render();
        }

        form.querySelectorAll('[data-extend-months]').forEach(btn => btn.addEventListener('click', () => {
            setDates(extend(values(), Number(btn.dataset.extendMonths)));
            endInput.focus({ preventScroll: true });
        }));
        $('[data-start-today]').addEventListener('click', () => setDates(startToday(values())));
        reset.addEventListener('click', () => { setDates(initial); startInput.focus({ preventScroll: true }); });
        form.querySelectorAll('[data-reason]').forEach(btn => btn.addEventListener('click', () => {
            reason.value = appendReason(reason.value, btn.dataset.reason, reason.maxLength > 0 ? reason.maxLength : 500);
            reason.focus({ preventScroll: true });
            reason.setSelectionRange(reason.value.length, reason.value.length);
        }));
        // Soldaki takvim simgesine tıklamak takvimi açar (destekleyen tarayıcılarda); alanın kendisi klavyeyle yazılır.
        form.querySelectorAll('.date-input').forEach(box => box.addEventListener('click', e => {
            const input = box.querySelector('input');
            if (e.target === input) return;
            try { if (input.showPicker) input.showPicker(); } catch (err) { /* yalnız kullanıcı hareketiyle açılır */ }
            input.focus({ preventScroll: true });
        }));
        [startInput, endInput, feeInput].forEach(input => { input.addEventListener('input', render); input.addEventListener('change', render); });
        form.querySelectorAll('input[name="State"]').forEach(radio => radio.addEventListener('change', render));

        let confirmed = false;
        form.addEventListener('submit', e => {
            if (!confirmed && intent.confirm) {
                e.preventDefault();
                if (!window.confirm(intent.confirm)) return;
                confirmed = true;
                if (typeof form.requestSubmit === 'function') form.requestSubmit(submit); else form.submit();
                return;
            }
            confirmed = false;
            submit.disabled = true; // çift tıklama ikinci kez göndermesin; geri gelince açılır
        });
        window.addEventListener('pageshow', () => { submit.disabled = false; confirmed = false; });
        render();
    }

    if (typeof document !== 'undefined') {
        const form = document.querySelector('[data-license-form]');
        if (form) bind(form);
    }
    return { summarize, feeHelp, diffRows, stateIntent, appendReason, extend, startToday, END_BEFORE_START };
})();

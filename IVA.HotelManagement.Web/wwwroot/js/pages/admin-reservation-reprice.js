(function (root) {
    'use strict';
    const currencyReason = 'Fiyat önerisi TL tarifesidir; döviz dönüşümü yapılmaz. Tutarı seçilen para biriminde elle girin.';
    const money = value => '₺' + Number(value).toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const suggestionLine = data => 'Yeni fiyat önerisi: ' + money(data.totalPrice) + ' (şu an ' + money(data.currentTotal) + ')';
    function breakdown(data) {
        const lines = [];
        if (data.roomPrice > 0) lines.push('Oda ' + money(data.roomPrice));
        if (data.childFee > 0) lines.push('Çocuk ücreti ' + money(data.childFee));
        if (data.extrasTotal > 0) lines.push('Ek hizmetler ' + money(data.extrasTotal));
        if (data.ratePlanName) lines.push('Plan: ' + data.ratePlanName);
        return lines.join(' · ');
    }
    const creditLine = data => data.paidAmount > data.totalPrice
        ? 'Yeni toplam alınan ödemenin (' + money(data.paidAmount) + ") altında. Kaydetmeden önce rezervasyon detayındaki Tahsilatlar'dan geri alın ya da iade yapın." : '';
    function conflictLine(data) {
        if (data.available) return '';
        const months = ['Oca', 'Şub', 'Mar', 'Nis', 'May', 'Haz', 'Tem', 'Ağu', 'Eyl', 'Eki', 'Kas', 'Ara'];
        const short = date => { const [, m, d] = date.split('-').map(Number); return d + ' ' + months[m - 1]; };
        const dates = (data.conflicts || []).map(c => {
            const [, m, d] = c.checkIn.split('-').map(Number);
            return (m === Number(c.checkOut.split('-')[1]) ? d : short(c.checkIn)) + '–' + short(c.checkOut);
        }).join(', ');
        return dates ? 'Bu oda bu tarihlerde dolu; çıkarın ya da tarihleri değiştirin. Çakışan rezervasyon kaydedilemez. · ' + dates
            : 'Bu günler takvimde kapatılmış (ör. başka kanaldan dolu). Panelden yine de kaydedilebilir; önce kontrol edin.';
    }
    const fingerprint = state => JSON.stringify([state.roomId, state.checkIn, state.checkOut, state.guestCount, state.childCount, state.childAges]);
    const closed = state => state.closed || state.status === '3' || state.status === '4';
    function localReason(state) {
        if (state.currency !== 'TL') return currencyReason;
        if (state.childAges.length !== Number(state.childCount) || state.childAges.some(age => age === ''))
            return 'Fiyat önerisi için çocuk yaşlarını tamamlayın.';
        return '';
    }
    function applyPrice(input, data) {
        input.value = Number(data.totalPrice).toFixed(2);
    }
    // Debounce and response ordering are independent of the DOM; a stale quote can never be applied.
    function createRepricer(options) {
        const initial = fingerprint(options.read());
        let timer, version = 0, quote = null, quoteState = null;
        const schedule = options.schedule || setTimeout, cancel = options.cancel || clearTimeout;
        function changed() {
            cancel(timer);
            const seq = ++version, state = options.read();
            quote = null; quoteState = null;
            if (closed(state) || fingerprint(state) === initial) { options.render(null); return; }
            const reason = localReason(state);
            if (reason) { options.render({ reason }); return; }
            options.render({ reason: 'Fiyat önerisi hesaplanıyor…' });
            timer = schedule(async function () {
                try {
                    const data = await options.request(state);
                    if (seq !== version) return;
                    if (data.success && data.eligible) { quote = data; quoteState = state; }
                    options.render(data);
                } catch (_) {
                    if (seq === version) options.render({ reason: 'Fiyat önerisi alınamadı; tekrar deneyin veya tutarı elle girin.' });
                }
            }, 400);
        }
        function apply() {
            const state = options.read();
            if (!quote || closed(state) || localReason(state) || fingerprint(state) !== fingerprint(quoteState)) return false;
            options.apply(quote);
            options.render(quote, true);
            return true;
        }
        return { changed, apply, edited: function () { if (quote) options.render(quote, false); } };
    }
    const api = { money, suggestionLine, breakdown, creditLine, conflictLine, fingerprint, localReason, applyPrice, createRepricer };
    if (typeof module === 'object' && module.exports) { module.exports = api; return; }
    root.ReservationReprice = api;
    function bind() {
        const form = root.document.querySelector('[data-reservation-reprice]');
        if (!form) return;
        const field = name => form.elements.namedItem(name);
        const box = form.querySelector('[data-reprice-box]'), input = field('TotalPrice');
        function read() {
            return { roomId: field('RoomId').value, checkIn: field('CheckInDate').value, checkOut: field('CheckOutDate').value,
                guestCount: field('GuestCount').value, childCount: field('ChildCount').value,
                childAges: Array.from(form.querySelectorAll('[data-child-age]'), node => node.value),
                currency: field('Currency').value, status: field('Status').value, closed: form.dataset.repriceClosed === 'true' };
        }
        function text(selector, value) {
            const node = box.querySelector(selector); node.textContent = value || ''; node.hidden = !value;
        }
        const engine = createRepricer({
            read,
            request: async function (state) {
                const query = new URLSearchParams({ roomId: state.roomId, checkIn: state.checkIn,
                    checkOut: state.checkOut, guestCount: state.guestCount });
                state.childAges.forEach(age => query.append('childAges', age));
                const response = await root.fetch(form.dataset.repriceUrl + '?' + query, { cache: 'no-store' });
                if (!response.ok) throw new Error();
                return response.json();
            },
            apply: function (data) {
                applyPrice(input, data);
                input.dispatchEvent(new Event('input', { bubbles: true }));
                input.dispatchEvent(new Event('change', { bubbles: true }));
            },
            render: function (data, applied) {
                const eligible = data?.success && data?.eligible;
                box.hidden = !data || !eligible && !data.reason;
                text('[data-reprice-line]', eligible ? suggestionLine(data) : data?.reason);
                text('[data-reprice-breakdown]', eligible ? breakdown(data) : '');
                text('[data-reprice-credit]', eligible ? creditLine(data) : '');
                text('[data-reprice-conflict]', eligible ? conflictLine(data) : '');
                box.querySelector('[data-reprice-apply]').hidden = !eligible || !!applied;
                text('[data-reprice-applied]', applied ? 'Uygulandı' : '');
            }
        });
        const names = ['RoomId', 'CheckInDate', 'CheckOutDate', 'GuestCount', 'ChildCount', 'Currency', 'Status'];
        function change(event) {
            if (names.includes(event.target.name) || event.target.hasAttribute('data-child-age')) engine.changed();
            else if (event.target === input && event.isTrusted) {
                // Hand edits after Apply no longer describe an applied suggestion.
                engine.edited();
            }
        }
        form.addEventListener('input', change);
        form.addEventListener('change', change);
        box.querySelector('[data-reprice-apply]').addEventListener('click', engine.apply);
    }
    if (root.document.readyState === 'loading') root.document.addEventListener('DOMContentLoaded', bind); else bind();
})(typeof window === 'undefined' ? globalThis : window);

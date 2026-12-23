// Panel Yeni Rezervasyon (14.11.2026): 1 · Tarihler (bütün odalar için ortak), 2 · Odalar (oda kartı başına kişi, canlı
// müsaitlik + fiyat — CalculatePrice; altta eklenebilir odalar — RoomAvailability), 3 · Misafir, 4 · katlı Ayrıntılar.
// Telefonda özet + kayıt düğmesi ekranın altında sabit, masaüstünde sağda özet kartı. Tek kart eski tek odalı formla aynı
// alanları gönderir (RoomId, GuestCount, ChildCount, ChildAges, TotalPrice); ikinci ve sonraki kartlar ExtraRooms[i].…
// Fiyat önerisi alınan ön ödemeyi hiç değiştirmez, elle girilen oda tutarını da sessizce ezmez.
(() => {
    'use strict';

    // ===== Saf yardımcılar (Node testi: IVA.HotelManagement.Tests/js/reservation-create.test.js) =====
    const MONTHS = ['Oca', 'Şub', 'Mar', 'Nis', 'May', 'Haz', 'Tem', 'Ağu', 'Eyl', 'Eki', 'Kas', 'Ara'];
    const parts = iso => (iso || '').split('-').map(Number);
    const shortDate = iso => { const [, m, d] = parts(iso); return d + ' ' + MONTHS[m - 1]; };
    // "14–17 Kas", ay değişirse "30 Kas–2 Ara".
    function stayRange(checkIn, checkOut) {
        const [, m1, d1] = parts(checkIn), [, m2] = parts(checkOut);
        return m1 === m2 ? d1 + '–' + shortDate(checkOut) : shortDate(checkIn) + '–' + shortDate(checkOut);
    }
    function nights(checkIn, checkOut) {
        const [y1, m1, d1] = parts(checkIn), [y2, m2, d2] = parts(checkOut);
        if (!y1 || !y2) return 0;
        return Math.round((Date.UTC(y2, m2 - 1, d2) - Date.UTC(y1, m1 - 1, d1)) / 86400000);
    }
    // "7.500 ₺", "7.500,50 ₺", "120 USD"; boş/geçersizse ''.
    function money(value, currency) {
        if (value === '' || value === null || value === undefined) return '';
        const number = Number(value);
        if (!Number.isFinite(number)) return '';
        const cents = Math.round(Math.abs(number) * 100);
        const whole = String(Math.floor(cents / 100)).replace(/\B(?=(\d{3})+(?!\d))/g, '.');
        const fraction = cents % 100 ? ',' + String(cents % 100).padStart(2, '0') : '';
        const code = !currency || currency === 'TL' ? '₺' : currency;
        return (number < 0 ? '-' : '') + whole + fraction + ' ' + code;
    }
    // Oda seçeneği "Bungalov 1 (Oda B1)" → "Bungalov 1".
    const roomName = text => (text || '').replace(/\s*\(Oda [^)]*\)\s*$/, '').trim() || (text || '').trim();
    const conflictText = conflicts => (conflicts || []).map(c => stayRange(c.checkIn, c.checkOut)).join(', ');
    // Kısa sonuç ve durumu: ok (müsait), full (çakışan kayıt), closed (takvimde kapalı gün).
    function result(room, data, withPrice) {
        if (data.available) {
            const text = [room + ' müsait', data.nights + ' gece'];
            if (withPrice) text.push(money(data.totalPrice, 'TL'));
            return { state: 'ok', text: text.join(' · ') };
        }
        const dates = conflictText(data.conflicts);
        if (dates) return { state: 'full', text: room + ' bu tarihlerde dolu · ' + dates };
        return { state: 'closed', text: room + ': bu günler takvimde kapalı' };
    }
    // Oda kartındaki satır (oda adı kartın başlığında): "Müsait · 3 gece · 7.500 ₺" / "Dolu · 12–15 Kas" / "Takvimde kapalı".
    function cardResult(data, withPrice) {
        if (data.available) {
            const text = ['Müsait', data.nights + ' gece'];
            if (withPrice) text.push(money(data.totalPrice, 'TL'));
            return { state: 'ok', text: text.join(' · ') };
        }
        const dates = conflictText(data.conflicts);
        if (dates) return { state: 'full', text: 'Dolu · ' + dates };
        return { state: 'closed', text: 'Bu günler takvimde kapalı' };
    }
    // Sayının iyelik eki: 1'i, 2'si, 3'ü, 6'sı, 9'u, 10'u, 40'ı, 100'ü.
    function possessive(n) {
        const units = ['ı', 'i', 'si', 'ü', 'ü', 'i', 'sı', 'si', 'i', 'u'];
        const tens = ['', 'u', 'si', 'u', 'ı', 'si', 'ı', 'i', 'i', 'ı'];
        if (n === 0) return 'ı';
        if (n % 10) return units[n % 10];
        if (n % 100) return tens[(n % 100) / 10];
        return n % 1000 ? 'ü' : 'i';
    }
    // "Odalar" başlığı: "4 birimden 3'ü müsait".
    function availabilityText(total, free) {
        if (!total) return '';
        if (total === 1) return free ? 'Müsait' : 'Bu tarihlerde müsait değil';
        if (free === total) return total + ' birimin hepsi müsait';
        if (free === 0) return total + ' birimden hiçbiri müsait değil';
        return total + ' birimden ' + free + "'" + possessive(free) + ' müsait';
    }
    // Ön ödemenin odalara bölünmesi (sunucudaki SplitByTotals ile aynı kural): oda tutarlarıyla orantılı, kuruşa yuvarlanır,
    // artan son odaya; toplam girilen tutara eşittir. Bütün tutarlar 0 ise eşit bölünür.
    function splitAmount(amount, totals) {
        const count = totals.length;
        if (!count) return [];
        const cents = Math.round((Number(amount) || 0) * 100);
        if (cents <= 0) return totals.map(() => 0);
        let weights = totals.map(t => Math.max(0, Number(t) || 0));
        if (!weights.some(w => w > 0)) weights = totals.map(() => 1);
        const sum = weights.reduce((a, b) => a + b, 0);
        let given = 0;
        const shares = weights.map((w, i) => {
            if (i === count - 1) return cents - given;
            const share = Math.round(cents * w / sum);
            given += share;
            return share;
        });
        return shares.map(c => c / 100);
    }
    // Alttaki çubuk: tek oda "14–17 Kas · 3 gece · Bungalov 1", çok oda "2 oda · 14–17 Kas · 3 gece"; dolu oda varsa "Dolu · …".
    function barText(rooms, checkIn, checkOut, full) {
        const count = rooms.length, n = nights(checkIn, checkOut);
        if (!count || n <= 0) return n > 0 ? 'Oda seçin' : 'Tarih ve oda seçin';
        const range = stayRange(checkIn, checkOut);
        return [full ? 'Dolu' : null].concat(count === 1 ? [range, n + ' gece', rooms[0]] : [count + ' oda', range, n + ' gece'])
            .filter(Boolean).join(' · ');
    }
    // Standart seçeneğinin pansiyonu seçili odalara göre.
    function standardLabel(roomIds, breakfastIds) {
        if (!roomIds.length) return 'Standart';
        const withBreakfast = roomIds.filter(id => breakfastIds.includes(String(id))).length;
        if (withBreakfast === roomIds.length) return 'Standart · Oda + Kahvaltı';
        return withBreakfast === 0 ? 'Standart · Sadece Oda' : 'Standart · odaya göre';
    }

    const api = { shortDate, stayRange, nights, money, roomName, conflictText, result, cardResult, possessive, availabilityText,
        splitAmount, barText, standardLabel };
    window.ReservationCreate = api;
    if (typeof document === 'undefined') return;

    // ===== Sayfa =====
    const form = document.getElementById('createForm');
    if (!form) return;
    const byId = id => document.getElementById(id);
    const checkIn = byId('checkInDate'), checkOut = byId('checkOutDate');
    const plan = byId('ratePlanSelect'), currency = byId('Currency'), paid = byId('paidAmount');
    const method = byId('PaymentMethod'), status = byId('Status'), source = byId('Source'), notes = byId('Notes');
    const cardsBox = byId('roomCards'), template = byId('roomCardTemplate'), chipsBox = byId('roomChips');
    const empty = byId('roomsEmpty'), roomsError = byId('roomsError'), roomsHead = byId('roomsAvailability');
    const nightsText = byId('nightsText'), paidSplit = byId('paidSplit');
    const bar = byId('createBar'), barStay = bar.querySelector('[data-bar-stay]'), barTotal = bar.querySelector('[data-bar-total]');
    const side = form.querySelector('.rc-side');
    const chips = Array.from(chipsBox.querySelectorAll('[data-add-room]'));
    const fullMoney = value => '₺' + value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const selectedText = select => select && select.selectedIndex >= 0 ? select.options[select.selectedIndex].text : '';
    const cards = () => Array.from(cardsBox.querySelectorAll('[data-room-card]'));
    const field = (card, name) => card.querySelector(`[data-field="${name}"]`);
    const states = new WeakMap(); // kart → { sequence, pending, suggestion, state, manual }
    let roomStates = {}, availabilitySequence = 0, availabilityPending;

    function validDates() {
        return !!(checkIn.value && checkOut.value) && !stayDates.invalid() && nights(checkIn.value, checkOut.value) > 0;
    }
    function fillCount(select, min, max, value) {
        select.replaceChildren();
        for (let i = min; i <= max; i++) {
            const option = document.createElement('option');
            option.value = String(i); option.textContent = String(i);
            select.append(option);
        }
        select.value = String(Math.min(Math.max(value, min), max));
    }
    function renderAges(card, values) {
        ChildAges.render(card.querySelector('[data-child-ages-area]'), parseInt(field(card, 'ChildCount').value, 10) || 0,
            window.ChildAgesConfig, values, () => { quote(card); refresh(); },
            { wrapClass: 'col-6 col-md-3', name: (card.dataset.prefix || '') + 'ChildAges' });
    }
    // İlk kart eski alan adlarıyla, sonrakiler ExtraRooms[i] ile gider; kart çıkarılınca adlar ve kimlikler yeniden sıralanır.
    function renumber(initial) {
        cards().forEach((card, index) => {
            const prefix = index === 0 ? '' : `ExtraRooms[${index - 1}].`;
            card.dataset.prefix = prefix;
            ['RoomId', 'GuestCount', 'ChildCount', 'TotalPrice'].forEach(name => { field(card, name).name = prefix + name; });
            [['GuestCount', 'rcGuests'], ['ChildCount', 'rcChildren'], ['TotalPrice', 'rcPrice']].forEach(([name, id]) => {
                const input = field(card, name), label = card.querySelector(`label[for="${input.id}"]`);
                input.id = id + index;
                if (label) label.htmlFor = input.id;
            });
            const area = card.querySelector('[data-child-ages-area]');
            area.id = 'rcAges' + index;
            // keep-place.js açık fiyat dökümünü kimliğiyle saklar; kopyalanan kartta kimlik tekrar etmesin.
            const breakdown = card.querySelector('[data-room-breakdown]');
            if (breakdown) breakdown.id = 'rcBreakdown' + index;
            renderAges(card, initial ? JSON.parse(area.dataset.childAges || '[]') : undefined);
        });
        empty.hidden = cards().length > 0;
    }

    function show(card, kind, text) {
        const st = states.get(card); st.state = kind;
        const box = card.querySelector('[data-room-status]');
        box.className = 'rc-room-status' + (kind ? ' is-' + kind : '');
        const icon = document.createElement('i');
        icon.setAttribute('aria-hidden', 'true');
        icon.className = 'bi ' + ({ ok: 'bi-check-circle-fill', full: 'bi-x-circle-fill', closed: 'bi-exclamation-triangle-fill',
            warn: 'bi-exclamation-circle', busy: 'bi-hourglass-split' }[kind] || 'bi-calendar-check');
        const label = document.createElement('span'); label.textContent = text;
        box.replaceChildren(icon, ' ', label);
    }
    const notice = (card, text) => { card.querySelector('[data-room-message]').textContent = text; };
    function row(card, label, value) {
        const line = document.createElement('div'); line.className = 'dg-row';
        const key = document.createElement('span'); key.className = 'dg-label'; key.textContent = label;
        const content = document.createElement('span'); content.className = 'dg-value'; content.textContent = value;
        line.append(key, content); card.querySelector('[data-room-summary]').append(line);
    }
    // Otomatik yazımda not gösterilmez (her kartta tekrar etmesin); elle "Önerilen fiyatı kullan" denince yazılır.
    function applySuggestion(card, quiet) {
        const st = states.get(card);
        if (st.suggestion === null) return;
        field(card, 'TotalPrice').value = st.suggestion.toFixed(2); st.manual = false;
        card.querySelector('[data-use-suggested]').hidden = true;
        notice(card, quiet ? '' : 'Önerilen fiyat yazıldı. Alınan ön ödeme değişmedi.');
        refresh();
    }

    // Bir odanın müsaitliği ve fiyat önerisi (tek odalı formdaki hesapla aynı uç: CalculatePrice).
    async function quote(card) {
        const st = states.get(card), current = ++st.sequence;
        const use = card.querySelector('[data-use-suggested]'), breakdown = card.querySelector('[data-room-breakdown]');
        st.pending?.abort(); st.suggestion = null; use.hidden = true;
        card.querySelector('[data-room-summary]').replaceChildren(); breakdown.hidden = true;
        if (!checkIn.value || !checkOut.value) { show(card, '', 'Tarih seçin; müsaitlik ve fiyat burada görünür.'); notice(card, ''); return; }
        if (stayDates.invalid()) { show(card, 'warn', 'Tarihleri düzeltin'); notice(card, StayDates.message); return; }
        const ages = ChildAges.read(card.querySelector('[data-child-ages-area]'));
        if (ages === null) { show(card, 'warn', 'Çocuk yaşlarını seçin'); notice(card, 'Fiyat önerisi için çocuk yaşlarını tamamlayın.'); return; }
        // Döviz seçiliyse müsaitlik yine sorulur (TL tarifesiyle), fiyat önerilmez.
        const priced = currency.value === 'TL';
        st.pending = new AbortController(); show(card, 'busy', 'Kontrol ediliyor…'); notice(card, '');
        const params = new URLSearchParams({ roomId: card.dataset.roomId, checkIn: checkIn.value, checkOut: checkOut.value,
            guestCount: field(card, 'GuestCount').value, currency: 'TL' });
        if (priced && plan.value) params.set('ratePlanId', plan.value);
        ages.forEach(age => params.append('childAges', age));
        try {
            const response = await fetch('/Admin/ReservationManagement/CalculatePrice?' + params,
                { signal: st.pending.signal, cache: 'no-store' });
            if (!response.ok) throw new Error('price request failed');
            const data = await response.json();
            if (current !== st.sequence || !card.isConnected) return;
            if (!data.success) {
                show(card, 'warn', data.message || 'Fiyat hesaplanamadı.');
                notice(card, data.message ? '' : 'Seçiminizi kontrol edin.');
                return;
            }
            const outcome = cardResult(data, priced);
            show(card, outcome.state, outcome.text);
            if (!priced) {
                notice(card, 'Fiyat önerisi TL tarifesidir; döviz dönüşümü yapılmaz. Standart seçip tutarı seçilen para biriminde elle girin.');
            } else {
                st.suggestion = data.totalPrice;
                row(card, 'Fiyat planı', data.ratePlanName || 'Standart');
                if (data.boardName) row(card, 'Pansiyon', data.boardName);
                if (data.nonRefundable) row(card, 'İptal koşulu', 'İade edilmez');
                row(card, 'Gece', data.nights + ' Gece'); row(card, 'Konaklama', fullMoney(data.roomPrice));
                row(card, 'Çocuk ücreti', fullMoney(data.childFee)); row(card, 'Ort. Gecelik', fullMoney(data.avgPerNight));
                row(card, 'Önerilen toplam', fullMoney(data.totalPrice));
                breakdown.hidden = false;
                if (!st.manual) applySuggestion(card, true);
                else if (Number(field(card, 'TotalPrice').value) !== data.totalPrice) {
                    use.hidden = false; notice(card, 'Elle girilen tutar korunuyor. İsterseniz önerilen fiyatı kullanabilirsiniz.');
                }
            }
            if (outcome.state === 'full') notice(card, 'Bu oda bu tarihlerde dolu; çıkarın ya da tarihleri değiştirin. Çakışan rezervasyon kaydedilemez.');
            if (outcome.state === 'closed') notice(card, 'Bu günler takvimde kapatılmış (ör. başka kanaldan dolu). Panelden yine de kaydedilebilir; önce kontrol edin.');
        } catch (error) {
            if (current === st.sequence && error.name !== 'AbortError') {
                show(card, 'warn', 'Kontrol edilemedi');
                notice(card, 'Fiyat hesaplanamadı. Lütfen tekrar deneyin; girilen tutar değişmedi.');
            }
        } finally {
            if (current === st.sequence) refresh();
        }
    }

    // Seçilen tarihlerde bütün odaların durumu: "+ Bungalov 2", dolu oda soluk ve tıklanmaz, takvimde kapalı oda eklenebilir.
    function syncChips() {
        const selected = new Set(cards().map(card => card.dataset.roomId));
        const known = Object.keys(roomStates).length > 0;
        let free = 0;
        chips.forEach(chip => {
            const id = chip.dataset.addRoom, state = roomStates[id] || '', name = chip.dataset.name;
            if (state === 'ok') free++;
            chip.hidden = selected.has(id);
            chip.disabled = state === 'full';
            chip.classList.toggle('is-closed', state === 'closed');
            chip.querySelector('[data-chip-text]').textContent = name
                + (state === 'full' ? ' dolu' : state === 'closed' ? ' · takvimde kapalı' : '');
            chip.setAttribute('aria-label', state === 'full' ? name + ' bu tarihlerde dolu' : name + ' odasını ekle');
        });
        roomsHead.textContent = known ? availabilityText(chips.length, free) : '';
        roomsHead.classList.toggle('is-none', known && free === 0);
    }
    async function loadAvailability() {
        const current = ++availabilitySequence;
        availabilityPending?.abort();
        if (!validDates()) { roomStates = {}; syncChips(); return; }
        availabilityPending = new AbortController();
        try {
            const response = await fetch('/Admin/ReservationManagement/RoomAvailability?'
                + new URLSearchParams({ checkIn: checkIn.value, checkOut: checkOut.value }),
                { signal: availabilityPending.signal, cache: 'no-store' });
            if (!response.ok) throw new Error('availability request failed');
            const data = await response.json();
            if (current !== availabilitySequence) return;
            roomStates = {};
            if (data.success) data.rooms.forEach(room => { roomStates[String(room.id)] = room.state; });
        } catch (error) {
            if (current !== availabilitySequence || error.name === 'AbortError') return;
            roomStates = {};
        }
        syncChips();
    }

    function wire(card) {
        states.set(card, { sequence: 0, pending: null, suggestion: null, state: '', manual: card.dataset.manual === 'true' });
        card.querySelector('[data-remove-room]').addEventListener('click', () => removeRoom(card));
        field(card, 'GuestCount').addEventListener('change', () => quote(card));
        field(card, 'ChildCount').addEventListener('change', () => { renderAges(card); quote(card); });
        field(card, 'TotalPrice').addEventListener('input', () => {
            const st = states.get(card); st.manual = true;
            card.querySelector('[data-use-suggested]').hidden = st.suggestion === null;
            notice(card, 'Elle girilen tutar korunuyor. İsterseniz önerilen fiyatı kullanabilirsiniz.');
        });
        card.querySelector('[data-use-suggested]').addEventListener('click', () => applySuggestion(card));
    }
    function addRoom(chip) {
        if (chip.disabled || cards().some(card => card.dataset.roomId === chip.dataset.addRoom)) return; // aynı oda iki kez olmaz
        const card = template.content.querySelector('[data-room-card]').cloneNode(true);
        const capacity = Math.min(Math.max(parseInt(chip.dataset.capacity, 10) || 1, 1), 8);
        const maxChildren = Math.max(parseInt(chip.dataset.maxChildren, 10) || 0, 0);
        card.dataset.roomId = chip.dataset.addRoom; card.dataset.capacity = String(capacity);
        card.dataset.maxChildren = String(maxChildren); card.dataset.manual = 'false';
        field(card, 'RoomId').value = chip.dataset.addRoom;
        card.querySelector('[data-room-name]').textContent = chip.dataset.name;
        card.querySelector('[data-remove-room]').setAttribute('aria-label', chip.dataset.name + ' odasını çıkar');
        card.querySelector('[data-child-ages-area]').dataset.childAges = '[]';
        fillCount(field(card, 'GuestCount'), 1, capacity, Math.min(2, capacity));
        fillCount(field(card, 'ChildCount'), 0, maxChildren, 0);
        field(card, 'TotalPrice').value = '0';
        cardsBox.append(card);
        wire(card);
        renumber();
        roomsError.textContent = '';
        syncChips(); syncStandardLabel(); quote(card); refresh();
        field(card, 'GuestCount').focus({ preventScroll: true });
    }
    function removeRoom(card) {
        const id = card.dataset.roomId;
        states.get(card).pending?.abort();
        card.remove();
        renumber(); syncChips(); syncStandardLabel(); refresh();
        const chip = chips.find(c => c.dataset.addRoom === id);
        if (chip && !chip.hidden) chip.focus({ preventScroll: true });
    }
    chips.forEach(chip => chip.addEventListener('click', () => addRoom(chip)));

    // Standart seçeneğinin pansiyonu seçili odalara göre: "Standart · Sadece Oda" / "Standart · Oda + Kahvaltı".
    const breakfastRooms = (plan.dataset.breakfastRooms || '').split(',').filter(Boolean);
    const standardOption = plan.querySelector('[data-standard-option]');
    function syncStandardLabel() {
        if (standardOption) standardOption.textContent = standardLabel(cards().map(card => card.dataset.roomId), breakfastRooms);
    }

    // Özet: alttaki çubuk (telefon) ve sağdaki kart (masaüstü) aynı bilgiyi gösterir.
    function updateSummary() {
        const list = cards(), names = list.map(card => card.querySelector('[data-room-name]').textContent);
        const prices = list.map(card => Number(field(card, 'TotalPrice').value) || 0);
        const total = prices.reduce((a, b) => a + b, 0);
        const full = list.some(card => states.get(card)?.state === 'full');
        const ready = list.length > 0 && validDates();
        barStay.textContent = barText(names, checkIn.value, validDates() ? checkOut.value : '', full);
        barTotal.textContent = ready || total > 0 ? money(total, currency.value) : '';
        bar.dataset.state = ready && full ? 'full' : '';
        nightsText.textContent = validDates()
            ? nights(checkIn.value, checkOut.value) + ' gece · ' + stayRange(checkIn.value, checkOut.value) : '';
        if (side) {
            side.querySelector('[data-side-stay]').textContent = validDates()
                ? stayRange(checkIn.value, checkOut.value) + ' · ' + nights(checkIn.value, checkOut.value) + ' gece' : 'Tarih seçin';
            side.querySelector('[data-side-rooms]').replaceChildren(...list.map((card, i) => {
                const state = states.get(card)?.state;
                const item = document.createElement('li');
                if (state === 'full' || state === 'closed') item.className = 'is-' + state;
                const name = document.createElement('span'); name.textContent = names[i];
                const value = document.createElement('span');
                value.textContent = state === 'full' ? 'dolu' : money(prices[i], currency.value);
                item.append(name, value);
                return item;
            }));
            side.querySelector('[data-side-total]').textContent = money(total, currency.value);
            const paidValue = Number(paid.value) || 0;
            side.querySelector('[data-side-paid]').textContent = paidValue > 0 ? 'Alınan ön ödeme ' + money(paidValue, currency.value) : '';
        }
        // Birden çok odada ön ödeme odalara tutarına göre bölünür (önizleme; kesin bölme sunucuda aynı kuralla).
        const paidValue = Number(paid.value) || 0;
        paidSplit.hidden = !(list.length > 1 && paidValue > 0);
        paidSplit.textContent = paidSplit.hidden ? '' : 'Ön ödeme oda tutarlarına göre bölünür: '
            + splitAmount(paidValue, prices).map((share, i) => names[i] + ' ' + money(share, currency.value)).join(' · ');
    }
    // Katlı bölümlerin başlığında seçili değer görünür; açmadan kontrol edilir.
    function updateSections() {
        const set = (name, text) => {
            const value = form.querySelector(`[data-section="${name}"] [data-section-value]`);
            if (value) value.textContent = text;
        };
        set('payment', [selectedText(method), 'ön ödeme ' + money(paid.value || 0, currency.value)].filter(Boolean).join(' · '));
        set('plan', selectedText(plan));
        set('status', [selectedText(status), selectedText(source)].filter(Boolean).join(' · '));
        const note = notes.value.trim();
        set('notes', note ? (note.length > 28 ? note.slice(0, 28) + '…' : note) : 'Yok');
    }
    function refresh() { updateSummary(); updateSections(); }

    function calculatePrice() {
        loadAvailability();
        cards().forEach(quote);
        refresh();
    }
    [plan, currency].forEach(el => el.addEventListener('change', () => cards().forEach(quote)));
    form.addEventListener('input', refresh);
    form.addEventListener('change', refresh);
    // Ters tarih: mesaj Çıkış Tarihi alanının altında (stay-dates.js, Düzenle formuyla ortak), fiyat sorulmaz.
    const stayDates = StayDates.bind(checkIn, checkOut, byId('checkOutError'), calculatePrice);

    // Geçersiz alanda gönderimde tarayıcı uyarısı ekranın dışında ya da katlı bölümde kalabilir: bölüm açılır, alan görünür olur.
    form.addEventListener('invalid', event => {
        const section = event.target.closest('details');
        if (section && !section.open) section.open = true;
        if (event.target === checkOut || event.target.closest('[data-room-card]')) event.target.scrollIntoView({ block: 'center' });
    }, true);
    // Oda seçilmeden gönderilmez; mesaj Odalar bölümünde.
    form.addEventListener('submit', event => {
        if (cards().length > 0) return;
        event.preventDefault();
        roomsError.textContent = 'En az bir oda seçin.';
        roomsError.scrollIntoView({ block: 'center' });
    });

    cards().forEach(wire);
    renumber(true);
    syncChips();
    syncStandardLabel();
    calculatePrice();
})();

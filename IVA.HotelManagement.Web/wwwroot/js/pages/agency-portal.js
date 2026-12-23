(() => {
    'use strict';

    const money = new Intl.NumberFormat('tr-TR', { style: 'currency', currency: 'TRY' });
    const monthName = new Intl.DateTimeFormat('tr-TR', { month: 'long', year: 'numeric' });
    const shortDate = new Intl.DateTimeFormat('tr-TR', { dateStyle: 'medium', timeZone: 'UTC' });

    function make(tag, value, className) {
        const element = document.createElement(tag);
        if (value != null) element.textContent = value;
        if (className) element.className = className;
        return element;
    }

    function optionText(option) {
        return option.label + ' · ' + money.format(option.total);
    }

    function fillOptions(select, options, selected = '') {
        select.replaceChildren(...options.map(option => {
            const item = make('option', optionText(option));
            item.value = option.ratePlanId == null ? '' : String(option.ratePlanId);
            return item;
        }));
        select.value = options.some(option => String(option.ratePlanId ?? '') === selected) ? selected : '';
    }

    if (typeof module === 'object' && module.exports) { module.exports = { optionText, fillOptions }; return; }

    function fromTemplate(id) {
        return document.getElementById(id).content.firstElementChild.cloneNode(true);
    }

    async function getJson(url, params, signal) {
        const response = await fetch(url + '?' + new URLSearchParams(params), {
            headers: { Accept: 'application/json' },
            signal
        });
        if (response.status === 401) throw new Error('Oturumunuz sona erdi. Yeniden giriş yapın.');
        if (!response.headers.get('content-type')?.includes('application/json')) throw new Error('');
        const data = await response.json();
        if (!response.ok) throw new Error(data.error || '');
        return data;
    }

    function bindChildAges(form) {
        const count = form.querySelector('[data-child-count]');
        const ages = form.querySelector('[data-child-ages]');
        if (!count || !ages) return;

        count.addEventListener('input', () => {
            const size = count.valueAsNumber;
            if (!Number.isInteger(size) || size < 0 || size > Number(count.max)) return;
            const saved = Array.from(ages.querySelectorAll('input'), input => input.value);
            const fields = Array.from({ length: size }, (_, index) => {
                const label = make('label', (index + 1) + '. çocuğun yaşı');
                const input = make('input');
                input.type = 'number';
                input.name = ages.dataset.fieldName;
                input.min = '0';
                input.max = form.dataset.maxAge;
                input.value = saved[index] ?? '';
                input.required = true;
                label.append(input);
                return label;
            });
            ages.replaceChildren(...fields);
        });
    }

    function renderAmenities(card, amenities) {
        const list = card.querySelector('[data-card-amenities]');
        if (!amenities.length) return;
        for (const amenity of amenities.slice(0, 3)) {
            const item = make('li');
            item.title = amenity.name;
            const icon = make('i', null, amenity.iconClass || 'bi bi-check');
            icon.setAttribute('aria-hidden', 'true');
            item.append(icon, make('span', amenity.name, 'visually-hidden'));
            list.append(item);
        }
        if (amenities.length > 3) {
            list.append(make('li', '+' + (amenities.length - 3)));
        }
        list.hidden = false;
    }

    function renderRoom(room, nights) {
        const card = fromTemplate('agency-room-card');
        card.querySelector('[data-card-name]').textContent = room.name;
        const facts = card.querySelector('[data-card-facts]');
        facts.textContent = facts.title = room.facts;
        facts.hidden = !room.facts;
        card.querySelector('[data-card-capacity]').textContent =
            room.capacity + ' yetişkin' + (room.maxChildren ? ' + ' + room.maxChildren + ' çocuk' : '');
        const priceList = card.querySelector('[data-plan-price]');
        priceList.replaceChildren(...room.options.map(option => make('span', optionText(option), 'agency-option-price')));
        card.querySelector('[data-card-stay]').textContent = nights + ' gece toplamı';

        if (room.image) {
            const image = card.querySelector('[data-card-image]');
            image.src = room.image;
            image.srcset = room.imageSrcSet;
            image.alt = room.imageAlt;
            image.hidden = false;
            card.querySelector('[data-card-placeholder]').hidden = true;
        }
        renderAmenities(card, room.amenities);
        return card;
    }

    function appendHidden(parent, name, value) {
        const input = make('input');
        input.type = 'hidden';
        input.name = name;
        input.value = value;
        parent.append(input);
    }

    function reservationForm(section, room, search) {
        const form = fromTemplate('agency-reservation-form');
        const fields = form.querySelector('[data-stay-fields]');
        const checkIn = search.get('checkIn');
        const checkOut = search.get('checkOut');
        const guests = search.get('guestCount');
        const children = search.get('childCount');
        fields.append(make('p', shortDate.format(new Date(checkIn)) + ' – ' + shortDate.format(new Date(checkOut)) +
            ' · ' + guests + ' yetişkin' + (Number(children) ? ' · ' + children + ' çocuk' : ''), 'agency-muted'));
        appendHidden(fields, 'RoomId', room.id);
        appendHidden(fields, 'CheckInDate', checkIn);
        appendHidden(fields, 'CheckOutDate', checkOut);
        appendHidden(fields, 'GuestCount', guests);
        appendHidden(fields, 'ChildCount', children);
        for (const age of search.getAll('childAges')) appendHidden(fields, 'ChildAges', age);

        bindPrice(form, section.dataset.priceUrl, () => ({ roomId: room.id, checkIn, checkOut, guestCount: guests }), room.options);
        return form;
    }

    function bindPrice(form, url, parameters, initialOptions) {
        const select = form.querySelector('[data-rate-plan]');
        if (!select) return;
        const quote = form.querySelector('[data-price-preview]');
        const submit = form.querySelector('[type=submit]');
        const show = total => { quote.textContent = 'Seçilen seçenekle toplam ' + money.format(total); };
        if (initialOptions) {
            fillOptions(select, initialOptions);
            show(initialOptions[0].total);
        }
        let request;
        async function refresh() {
            request?.abort();
            request = new AbortController();
            const { signal } = request;
            const selected = select.value;
            submit.disabled = true;
            quote.textContent = 'Fiyat seçenekleri hesaplanıyor…';
            try {
                // Standard quote returns all currently valid, server-priced options for this room/stay.
                const result = await getJson(url, parameters(), signal);
                if (signal.aborted) return;
                fillOptions(select, result.options, selected);
                const option = result.options.find(option => String(option.ratePlanId ?? '') === select.value);
                show(option.total);
                if (select.value !== selected) quote.textContent += ' Önceki seçenek sunulmuyor; Standart seçildi.';
                submit.disabled = false;
            } catch (error) {
                if (!signal.aborted) quote.textContent = error.message || 'Fiyat alınamadı. Seçeneği veya tarihleri değiştirip tekrar deneyin.';
            }
        }
        select.addEventListener('change', refresh);
        if (form.matches?.('[data-edit-form]')) {
            form.addEventListener('change', event => {
                if (['RoomId', 'CheckInDate', 'CheckOutDate', 'GuestCount'].includes(event.target.name)) refresh();
            });
            const details = form.closest('details');
            details.addEventListener('toggle', () => { if (details.open) refresh(); else request?.abort(); });
        }
    }

    function calendarPanel(section, room, date) {
        const panel = fromTemplate('agency-calendar');
        const [year, month] = date.split('-').map(Number);
        const period = new Date(year, month - 1, 1);
        const heading = panel.querySelector('[data-calendar-month]');
        const status = panel.querySelector('[data-calendar-status]');
        const days = panel.querySelector('[data-calendar-days]');
        const previous = panel.querySelector('[data-calendar-previous]');
        const next = panel.querySelector('[data-calendar-next]');
        let request;

        async function load() {
            request?.abort();
            request = new AbortController();
            const { signal } = request;
            const year = period.getFullYear();
            const month = period.getMonth() + 1;
            heading.textContent = monthName.format(period);
            previous.disabled = year === 2020 && month === 1;
            next.disabled = year === 2035 && month === 12;
            status.textContent = 'Takvim yükleniyor…';
            days.replaceChildren();

            try {
                const data = await getJson(section.dataset.calendarUrl, { roomId: room.id, year, month }, signal);
                if (signal.aborted) return;
                if (!data.days.length) {
                    status.textContent = 'Bu ay için takvim bulunamadı.';
                    return;
                }
                status.textContent = 'Müsait günler vurgulanır.';
                const headers = ['Pt', 'Sa', 'Ça', 'Pe', 'Cu', 'Ct', 'Pa'].map(day => make('span', day));
                const blanks = Array.from({ length: (period.getDay() + 6) % 7 }, () => make('span'));
                const dates = data.days.map(day => {
                    const iso = day.date.slice(0, 10);
                    const past = iso < section.dataset.today;
                    const available = !past && ['available', 'checkout'].includes(day.status);
                    const cell = make('time', day.day, available ? 'agency-calendar-available' : 'agency-calendar-unavailable');
                    cell.dateTime = iso;
                    const label = past ? 'Geçmiş' : available ? 'Müsait' : 'Müsait değil';
                    cell.title = shortDate.format(new Date(iso)) + ' · ' + label;
                    cell.setAttribute('aria-label', cell.title);
                    return cell;
                });
                days.replaceChildren(...headers, ...blanks, ...dates);
            } catch (error) {
                if (!signal.aborted) status.textContent = error.message.startsWith('Oturumunuz') ? error.message : 'Takvim yüklenemedi.';
            }
        }

        for (const [button, direction] of [[previous, -1], [next, 1]]) {
            button.addEventListener('click', () => {
                period.setMonth(period.getMonth() + direction);
                load();
            });
        }
        load();
        return panel;
    }

    function bindSearch(section) {
        const form = section.querySelector('[data-search-form]');
        const results = section.querySelector('[data-search-results]');
        const status = section.querySelector('[data-search-status]');
        const checkIn = form.elements.checkIn;
        const checkOut = form.elements.checkOut;
        let searchRequest;
        let closeReservation;
        bindChildAges(form);

        form.addEventListener('input', () => {
            searchRequest?.abort();
            results.replaceChildren();
            status.textContent = '';
            closeReservation = undefined;

            if (checkIn.value) {
                const nextDay = new Date(checkIn.value);
                nextDay.setUTCDate(nextDay.getUTCDate() + 1);
                checkOut.min = nextDay.toISOString().slice(0, 10);
                if (checkOut.value < checkOut.min) checkOut.value = checkOut.min;
            }
        });

        form.addEventListener('submit', async event => {
            event.preventDefault();
            searchRequest?.abort();
            searchRequest = new AbortController();
            const { signal } = searchRequest;
            const search = new URLSearchParams(new FormData(form));
            results.replaceChildren();
            closeReservation = undefined;
            status.textContent = 'Müsait odalar aranıyor…';
            try {
                const data = await getJson(form.action, search, signal);
                if (signal.aborted) return;
                status.textContent = data.rooms.length ? data.rooms.length + ' müsait oda' : 'Seçilen tarihler ve kişi sayısı için müsait oda yok.';
                for (const room of data.rooms) {
                    const card = renderRoom(room, data.nights);
                    const action = make('button', section.dataset.actionLabel, 'guest-room-card-primary');
                    action.type = 'button';
                    action.setAttribute('aria-expanded', 'false');
                    const holder = make('div');
                    holder.id = 'agency-reserve-' + room.id;
                    action.setAttribute('aria-controls', holder.id);
                    card.querySelector('[data-card-action]').append(action, holder);
                    action.addEventListener('click', () => {
                        const wasOpen = holder.hasChildNodes();
                        closeReservation?.();
                        closeReservation = undefined;
                        if (wasOpen) return;
                        const reserve = reservationForm(section, room, search);
                        holder.append(reserve);
                        action.setAttribute('aria-expanded', 'true');
                        action.textContent = 'Formu kapat';
                        reserve.elements.GuestName.focus();
                        closeReservation = () => {
                            holder.replaceChildren();
                            action.setAttribute('aria-expanded', 'false');
                            action.textContent = section.dataset.actionLabel;
                        };
                    });

                    const toggle = card.querySelector('[data-room-info]');
                    toggle.textContent = 'Takvimi gör';
                    toggle.setAttribute('aria-expanded', 'false');
                    const calendar = card.querySelector('[data-card-assignments]');
                    calendar.id = 'agency-calendar-' + room.id;
                    toggle.setAttribute('aria-controls', calendar.id);
                    calendar.hidden = true;
                    toggle.addEventListener('click', () => {
                        calendar.hidden = !calendar.hidden;
                        toggle.setAttribute('aria-expanded', String(!calendar.hidden));
                        toggle.textContent = calendar.hidden ? 'Takvimi gör' : 'Takvimi gizle';
                        if (!calendar.hidden && !calendar.hasChildNodes()) {
                            calendar.append(calendarPanel(section, room, search.get('checkIn')));
                        }
                    });
                    results.append(card);
                }
            } catch (error) {
                if (!signal.aborted) status.textContent = error.message || 'Arama tamamlanamadı. Tekrar deneyin.';
            }
        });
    }

    const search = document.querySelector('[data-agency-search]');
    if (search) bindSearch(search);
    document.querySelectorAll('[data-edit-form]').forEach(form => {
        bindChildAges(form);
        bindPrice(form, form.dataset.priceUrl, () => ({
            roomId: form.elements.RoomId.value, checkIn: form.elements.CheckInDate.value,
            checkOut: form.elements.CheckOutDate.value, guestCount: form.elements.GuestCount.value
        }));
    });
    document.querySelector('[data-agency-print]')?.addEventListener('click', () => window.print());
})();

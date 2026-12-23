// Heritage (Faz 6.8b): panel rezervasyon formunda telefon/e-posta yazılınca misafir tanınır.
// Kara listedeyse kırmızı uyarı, tanınan misafirse kısa bilgi + profil bağlantısı. Kayıt engellenmez.
// Kullanım: <div data-guest-lookup data-exclude-id="12" hidden></div> (formun içinde; GuestPhone/GuestEmail alanları).
(function () {
    'use strict';

    function init(box) {
        var form = box.closest('form');
        if (!form) return;
        var phone = form.querySelector('[name="GuestPhone"]');
        var email = form.querySelector('[name="GuestEmail"]');
        var tokenEl = form.querySelector('input[name="__RequestVerificationToken"]');
        if (!tokenEl || (!phone && !email)) return;
        var excludeId = box.getAttribute('data-exclude-id') || '';
        var baseClass = box.className;
        var seq = 0;
        var last = null;

        function render(data) {
            box.replaceChildren();
            if (!data || !data.found && !data.blacklisted) { box.hidden = true; return; }
            box.hidden = false;
            box.className = (baseClass ? baseClass + ' ' : '') + 'alert py-2 px-3 ' +(data.blacklisted ? 'alert-danger' : 'alert-info');
            var title = document.createElement('strong');
            title.textContent = data.blacklisted ? 'Bu misafir kara listede.' : 'Tanınan misafir';
            box.appendChild(title);
            var parts = [];
            if (data.found && data.name) parts.push(data.name);
            if (data.stays > 0) parts.push(data.stays + ' konaklama');
            if (parts.length) box.appendChild(document.createTextNode(' ' + parts.join(' · ')));
            if (data.note) {
                var note = document.createElement('div');
                note.className = 'guest-note-text';
                note.textContent = data.note;
                box.appendChild(note);
            }
            if (data.profileUrl) {
                var link = document.createElement('a');
                link.href = data.profileUrl;
                link.target = '_blank';
                link.rel = 'noopener';
                link.textContent = 'Profili aç';
                box.appendChild(document.createTextNode(' '));
                box.appendChild(link);
            }
        }

        function check() {
            var p = phone ? phone.value.trim() : '';
            var e = email ? email.value.trim() : '';
            var digits = p.replace(/\D/g, '');
            if (digits.length < 7 && e.indexOf('@') < 1) { last = null; render(null); return; }
            var key = digits + '|' + e.toLowerCase();
            if (key === last) return;
            last = key;
            var mine = ++seq;
            var body = new URLSearchParams();
            body.append('phone', p);
            body.append('email', e);
            if (excludeId) body.append('excludeId', excludeId);
            body.append('__RequestVerificationToken', tokenEl.value);
            fetch('/Admin/Guest/Lookup', {
                method: 'POST',
                body: body,
                credentials: 'same-origin',
                headers: { 'X-Requested-With': 'XMLHttpRequest' }
            })
                .then(function (r) { return r.ok ? r.json() : null; })
                .then(function (data) { if (mine === seq) render(data); })
                .catch(function () { if (mine === seq) render(null); });
        }

        [phone, email].forEach(function (el) {
            if (el) el.addEventListener('change', check);
        });
        check();
    }

    document.querySelectorAll('[data-guest-lookup]').forEach(init);
})();

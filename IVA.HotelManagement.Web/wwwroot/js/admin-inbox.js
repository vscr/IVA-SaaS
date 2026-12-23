// ===== PANEL MESAJ KUTUSU (26.09.2026) =====
// Üst çubuktaki zarf: okunmamış misafir mesajı sayısı (kırmızı rozet) + son okunmamışlar.
// İlk hali sunucuda basılır; SignalR (/hubs/inbox) yeni mesajda ve okundu/silindi işaretinde
// tüm açık panelleri anında günceller. Bağlantı yoksa sayfa sunucu değeriyle çalışmaya devam eder.
// Diğer sayfalar "admin-inbox" olayını dinleyebilir (ör. Misafir Mesajları listesi).
(function () {
    var root = document.getElementById('adminInbox');
    // Gömülü sayfada (Bugün → Takvim/Raporlar sekmesi) üst çubuk yok; ikinci hub bağlantısı açılmasın.
    if (document.documentElement.classList.contains('admin-embed')) return;
    if (!root) return;

    var badge = root.querySelector('[data-inbox-count]');
    var list = root.querySelector('[data-inbox-list]');
    var summary = root.querySelector('[data-inbox-summary]');
    var button = root.querySelector('[data-inbox-button]');
    var baseTitle = document.title.replace(/^\(\d+\+?\)\s*/, '');
    var listUrl = root.dataset.listUrl || '/Admin/ContactMessage';

    var rtf = window.Intl && Intl.RelativeTimeFormat ? new Intl.RelativeTimeFormat('tr', { numeric: 'auto' }) : null;

    function ago(iso) {
        var t = Date.parse(iso);
        if (isNaN(t)) return '';
        var sec = Math.round((t - Date.now()) / 1000);
        var abs = Math.abs(sec);
        if (abs < 45) return 'az önce';
        if (!rtf) return new Date(t).toLocaleString('tr-TR');
        if (abs < 3600) return rtf.format(Math.round(sec / 60), 'minute');
        if (abs < 86400) return rtf.format(Math.round(sec / 3600), 'hour');
        if (abs < 86400 * 7) return rtf.format(Math.round(sec / 86400), 'day');
        return new Date(t).toLocaleDateString('tr-TR', { day: 'numeric', month: 'short' });
    }

    function refreshTimes() {
        root.querySelectorAll('time[data-utc]').forEach(function (el) {
            el.textContent = ago(el.getAttribute('data-utc'));
        });
    }

    function el(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) e.className = cls;
        if (text != null) e.textContent = text;   // metin her zaman düz yazı olarak basılır
        return e;
    }

    function renderList(items) {
        list.innerHTML = '';
        if (!items || !items.length) {
            list.appendChild(el('div', 'inbox-empty', 'Okunmamış mesaj yok.'));
            return;
        }
        items.forEach(function (m) {
            var a = el('a', 'inbox-item');
            a.href = listUrl + '#msg-' + m.id;
            var top = el('span', 'inbox-item-top');
            top.appendChild(el('span', 'inbox-item-name', m.name));
            var time = el('time', 'inbox-item-time');
            time.setAttribute('data-utc', m.createdAtUtc);
            top.appendChild(time);
            a.appendChild(top);
            a.appendChild(el('span', 'inbox-item-text', m.preview));
            list.appendChild(a);
        });
        refreshTimes();
    }

    function setCount(n) {
        n = n || 0;
        badge.textContent = n > 99 ? '99+' : String(n);
        badge.hidden = n === 0;
        if (summary) summary.textContent = n === 0 ? 'Hepsi okundu' : n + ' okunmamış';
        if (button) button.setAttribute('aria-label', 'Misafir mesajları' + (n ? ' (' + n + ' okunmamış)' : ''));
        document.title = (n ? '(' + (n > 99 ? '99+' : n) + ') ' : '') + baseTitle;
    }

    function pulse() {
        root.classList.remove('has-new');
        void root.offsetWidth;            // animasyonu yeniden başlat
        root.classList.add('has-new');
    }

    function apply(payload) {
        if (!payload || !payload.snapshot) return;
        setCount(payload.snapshot.unread);
        renderList(payload.snapshot.latest);
        if (payload.newMessage) pulse();
        document.dispatchEvent(new CustomEvent('admin-inbox', { detail: payload }));
    }

    setCount(parseInt(root.dataset.unread || '0', 10));
    refreshTimes();
    setInterval(refreshTimes, 60000);

    // SaaS: SignalR yok; sekme görünürken dakikada bir yoklanır. Bilinen en yeni okunmamıştan daha
    // yeni bir mesaj gelirse "yeni mesaj" sayılır (rozet titrer, liste sayfası düğme gösterir).
    var newestId = parseInt(root.dataset.newest || '0', 10);
    var inboxUrl = root.dataset.inboxUrl || (listUrl + '/Inbox');

    document.addEventListener('admin-inbox-refresh', function (e) {
        var latest = e.detail && e.detail.snapshot && e.detail.snapshot.latest;
        if (latest && latest.length) newestId = Math.max(newestId, latest[0].id);
        apply(e.detail);
    });

    function poll() {
        if (document.hidden) return;
        fetch(inboxUrl, { cache: 'no-store', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { return r.ok && !r.redirected ? r.json() : null; })
            .then(function (snapshot) {
                if (!snapshot) return;
                var top = snapshot.latest && snapshot.latest.length ? snapshot.latest[0] : null;
                var isNew = top && top.id > newestId;
                if (top) newestId = Math.max(newestId, top.id);
                apply({ snapshot: snapshot, newMessage: isNew ? top : null });
            })
            .catch(function () { /* sunucu değeriyle devam */ });
    }

    setInterval(poll, 60000);
    document.addEventListener('visibilitychange', function () { if (!document.hidden) poll(); });
})();

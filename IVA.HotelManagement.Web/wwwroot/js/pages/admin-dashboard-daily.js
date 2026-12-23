// ===== Admin/Dashboard — günlük konaklama durumu kartı (16.11.2026) =====
// Takvimdeki "Günlük Konaklama Durumu" bölümünün hızlı işlemleri Bugün sayfasına taşındı. Giriş/çıkış aynı uç noktaya gider:
// POST /Admin/Calendar/UpdateDailyStatus (id, newStatus, date; antiforgery başlığı). Tarih kuralları sunucuda: bugün → giriş,
// geçmiş gece → çıkış (bugün çıkan misafir için kart dünkü geceyi gönderir). E-posta/KBS bildirimi sunucu yolunda aynı kalır.
// WhatsApp ve "Tahsilat al" düz bağlantıdır (betik gerekmez). Başarılı işlemden sonra kart sayfa yenilenmeden tazelenir
// (admin-dashboard-approval.js: IvaDashboard.refresh).
// Node testleri (IVA.HotelManagement.Tests/js/admin-dashboard-daily.test.js) createRunner'ı sahte bağımlılıklarla çağırır.
(function (root) {
    'use strict';

    var ENDPOINT = '/Admin/Calendar/UpdateDailyStatus';
    var CHECKED_IN = '2';
    var CHECKED_OUT = '3';

    /** Düğmenin data-* değerlerinden istek: { url, init }. */
    function buildRequest(data, token) {
        var body = new URLSearchParams({ id: String(data.dailyStatus), newStatus: String(data.status), date: String(data.date) });
        var headers = {
            'Content-Type': 'application/x-www-form-urlencoded',
            'X-Requested-With': 'XMLHttpRequest'
        };
        if (token) headers.RequestVerificationToken = token;
        return { url: ENDPOINT, init: { method: 'POST', headers: headers, body: body.toString(), credentials: 'same-origin' } };
    }

    /** Sonuç metni (rezervasyon detayındaki ifadelerle aynı) + varsa KBS notu. */
    function successText(status, kbsNote) {
        var text = String(status) === CHECKED_IN ? 'Misafirin girişi yapıldı.'
            : String(status) === CHECKED_OUT ? 'Misafirin çıkışı yapıldı.'
            : 'Durum güncellendi.';
        return text + (kbsNote || '');
    }

    /**
     * deps: fetch, confirm(message) → Promise<bool>, notice(text), error(text), refresh(), token() → string.
     * Döner: run(button) → Promise<'cancelled'|'done'|'failed'|'busy'>.
     */
    function createRunner(deps) {
        return async function run(button) {
            if (!button || button.disabled) return 'busy';
            var data = button.dataset || {};
            var question = data.dailyConfirm;
            button.disabled = true;
            if (question && !(await deps.confirm(question))) { button.disabled = false; return 'cancelled'; }

            var req = buildRequest(data, deps.token ? deps.token() : null);
            button.disabled = true;
            try {
                var resp = await deps.fetch(req.url, req.init);
                // Yetkisi olmayan istek AccessDenied sayfasına yönlenir (JSON değil).
                if (resp.redirected) throw new Error('Bu işlem için yetkiniz yok.');
                var json;
                try { json = await resp.json(); } catch (e) { throw new Error('Sunucu beklenmeyen bir yanıt verdi.'); }
                if (!json || !json.success) throw new Error((json && json.message) || 'Durum güncellenemedi.');
                deps.notice(successText(data.status, json.kbsNote));
                await deps.refresh();
                return 'done';
            } catch (err) {
                button.disabled = false;
                deps.error(err && err.message ? err.message : 'Durum güncellenirken bir hata oluştu.');
                return 'failed';
            }
        };
    }

    var api = { endpoint: ENDPOINT, buildRequest: buildRequest, successText: successText, createRunner: createRunner };

    if (typeof module === 'object' && module.exports) {
        module.exports = api;
        return;
    }
    root.AdminDashboardDaily = api;

    var doc = root.document;
    if (!doc) return;
    var run = createRunner({
        fetch: function (url, init) { return root.fetch(url, init); },
        confirm: function (message) {
            return root.PanelDialog
                ? root.PanelDialog.confirm(message, { title: 'Durum değişsin mi?', okText: 'Evet' })
                : Promise.resolve(root.confirm(message));
        },
        notice: function (text) { if (root.PanelDialog) root.PanelDialog.notice(text); else if (root.Toast) root.Toast.success(text); },
        error: function (text) { if (root.Toast) root.Toast.error(text); else root.alert(text); },
        refresh: function () {
            return root.IvaDashboard && root.IvaDashboard.refresh ? root.IvaDashboard.refresh() : root.location.reload();
        },
        token: function () {
            var input = doc.querySelector('#dashDaily input[name="__RequestVerificationToken"]')
                || doc.querySelector('input[name="__RequestVerificationToken"]');
            return input ? input.value : '';
        }
    });

    // Kart içeriği tazelemede yeniden yazıldığı için olay belgeye bağlanır.
    doc.addEventListener('click', function (e) {
        var button = e.target && e.target.closest ? e.target.closest('[data-daily-status]') : null;
        if (!button) return;
        e.preventDefault();
        run(button);
    });
})(typeof window !== 'undefined' ? window : this);

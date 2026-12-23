// 04.10.2026: Panelin onay/uyarı penceresi ve kısa bildirimi (tarayıcının alert/confirm'ü yerine).
//
//   PanelDialog.confirm(mesaj, { title, okText, cancelText, danger })  → Promise<bool>
//   PanelDialog.alert(mesaj, { title, type: 'info'|'success'|'warning'|'danger' }) → Promise<void>
//   PanelDialog.notice(sunucuNotu)  → hata geçiyorsa uyarı, değilse başarı kısa bildirimi (Toast)
//   PanelDialog.choose(mesaj, { title, choices: [{ value, text, variant }], cancelText, danger }) → Promise<value|null>
//   PanelDialog.toast(mesaj, { type })  → wwwroot/js/toast.js (işlem sonuçları yalnız kısa bildirimdir)
//
// Form onayı için betik yazma: forma ya da gönder düğmesine data-confirm="…" yaz.
// İsteğe bağlı: data-confirm-title, data-confirm-ok, data-confirm-danger="true|false"
// (yazılmazsa düğmenin sınıfında "danger" geçiyorsa tehlikeli işlem sayılır).
// Onaydan sonra form requestSubmit ile yeniden gönderilir; sayfanın kendi submit
// dinleyicileri (AJAX gönderimler) ancak o zaman çalışır.
//
// Bootstrap modalı açıkken pencere o modalın içine eklenir: modalın odak tuzağı odağı geri
// çalmasın, Esc yalnız bu pencereyi kapatsın diye.
(function () {
    'use strict';

    var icons = {
        info: 'bi-info-circle',
        success: 'bi-check-circle',
        warning: 'bi-exclamation-triangle',
        danger: 'bi-exclamation-octagon',
        confirm: 'bi-question-circle'
    };

    var queue = Promise.resolve();

    function el(tag, cls, text) {
        var node = document.createElement(tag);
        if (cls) node.className = cls;
        if (text != null) node.textContent = text;
        return node;
    }

    function hostFor() {
        var openModal = document.querySelector('.modal.show');
        return openModal || document.body;
    }

    // Tek pencere: aynı anda ikinci istek gelirse sıraya girer.
    function open(spec) {
        var run = function () {
            return new Promise(function (resolve) {
                var previousFocus = document.activeElement;
                var dialog = el('dialog', 'pd-dialog pd-' + spec.type);
                dialog.setAttribute('aria-labelledby', 'pdTitle');
                dialog.setAttribute('aria-describedby', 'pdMessage');

                var body = el('div', 'pd-body');
                var icon = el('div', 'pd-icon');
                icon.appendChild(el('i', 'bi ' + (icons[spec.type] || icons.info)));
                icon.setAttribute('aria-hidden', 'true');
                var text = el('div', 'pd-text');
                var title = el('h2', 'pd-title', spec.title);
                title.id = 'pdTitle';
                var message = el('p', 'pd-message', spec.message);
                message.id = 'pdMessage';
                text.appendChild(title);
                if (spec.message) text.appendChild(message);
                body.appendChild(icon);
                body.appendChild(text);

                var actions = el('div', 'pd-actions');
                var focusTarget = null;
                var settled = false;

                function finish(value) {
                    if (settled) return;
                    settled = true;
                    dialog.classList.add('pd-closing');
                    var done = function () {
                        if (dialog.open) dialog.close();
                        dialog.remove();
                        if (previousFocus && previousFocus.focus && document.contains(previousFocus)) {
                            try { previousFocus.focus({ preventScroll: true }); } catch (e) { }
                        }
                        resolve(value);
                    };
                    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) done();
                    else setTimeout(done, 120);
                }

                spec.buttons.forEach(function (b) {
                    var btn = el('button', 'btn ' + b.cls, b.text);
                    btn.type = 'button';
                    btn.addEventListener('click', function () { finish(b.value); });
                    actions.appendChild(btn);
                    if (b.focus) focusTarget = btn;
                });

                dialog.appendChild(body);
                dialog.appendChild(actions);

                // Esc ve arka plana tıklama = vazgeç. Esc'nin altta açık Bootstrap modalını da
                // kapatmaması için olay burada durdurulur.
                dialog.addEventListener('keydown', function (e) {
                    if (e.key === 'Escape') {
                        e.preventDefault();
                        e.stopPropagation();
                        finish(spec.cancelValue);
                    }
                });
                dialog.addEventListener('cancel', function (e) { e.preventDefault(); });
                dialog.addEventListener('click', function (e) {
                    if (e.target === dialog) finish(spec.cancelValue);
                });

                hostFor().appendChild(dialog);
                dialog.showModal();
                (focusTarget || actions.lastChild).focus();
            });
        };
        var result = queue.then(run, run);
        queue = result.then(function () { }, function () { });
        return result;
    }

    function confirmDialog(message, opts) {
        opts = opts || {};
        var danger = !!opts.danger;
        return open({
            type: danger ? 'danger' : 'confirm',
            title: opts.title || (danger ? 'Emin misiniz?' : 'Onaylıyor musunuz?'),
            message: message,
            cancelValue: false,
            buttons: [
                { text: opts.cancelText || 'Vazgeç', cls: 'btn-light pd-cancel', value: false, focus: danger },
                { text: opts.okText || 'Onayla', cls: danger ? 'btn-danger' : 'btn-admin-primary', value: true, focus: !danger }
            ]
        });
    }

    function alertDialog(message, opts) {
        opts = opts || {};
        var type = opts.type || 'info';
        var titles = { info: 'Bilgi', success: 'Tamamlandı', warning: 'Dikkat', danger: 'İşlem yapılamadı' };
        return open({
            type: type,
            title: opts.title || titles[type] || titles.info,
            message: message,
            cancelValue: undefined,
            buttons: [{ text: opts.okText || 'Tamam', cls: 'btn-admin-primary', value: undefined, focus: true }]
        });
    }

    // Sunucunun işlem sonrası notu (iade, KBS çıkışı): işlem sonucu olduğu için pencere değil kısa bildirimdir
    // (13.11.2026). İçinde hata geçiyorsa uyarı, değilse başarı.
    function noticeDialog(message) {
        var text = String(message || '').trim();
        if (!text) return Promise.resolve();
        var failed = /uyarı|başarısız|yapılamadı|kaydedilemedi/.test(text.toLocaleLowerCase('tr'));
        toast(text, { type: failed ? 'warning' : 'success' });
        return Promise.resolve();
    }

    function chooseDialog(message, opts) {
        opts = opts || {};
        var buttons = [{ text: opts.cancelText || 'Vazgeç', cls: 'btn-light pd-cancel', value: null, focus: true }];
        (opts.choices || []).forEach(function (c) {
            buttons.push({ text: c.text, cls: 'btn-' + (c.variant || 'admin-primary'), value: c.value });
        });
        return open({
            type: opts.danger ? 'danger' : 'confirm',
            title: opts.title || 'Nasıl devam edilsin?',
            message: message,
            cancelValue: null,
            buttons: buttons
        });
    }

    // Kısa bildirim: ortak bildirim bileşenine (wwwroot/js/toast.js) yönlendirilir; süre ve görünüm oradadır
    // (hata kullanıcı kapatana kadar kalır). Eski 'danger' türü 'error' sayılır.
    function toast(message, opts) {
        opts = opts || {};
        var type = opts.type === 'danger' ? 'error' : (opts.type || 'info');
        if (window.Toast) window.Toast.show({ type: type, text: message });
        else alertDialog(message, { type: type === 'error' ? 'danger' : type });
    }

    // Tehlikeli işlem: açık bayrak > düğmenin "danger" sınıfı > metinde silme/iptal/geri alınamaz.
    var dangerWords = /\bsil|kaldır|kalıcı|geri alınamaz|iptal|reddet/;

    function isDanger(form, submitter, message) {
        var flag = (submitter && submitter.getAttribute('data-confirm-danger')) || form.getAttribute('data-confirm-danger');
        if (flag) return flag === 'true';
        var btn = submitter || form.querySelector('[type="submit"], button:not([type])');
        if (btn && /danger/.test(btn.className)) return true;
        return dangerWords.test(String(message).toLocaleLowerCase('tr'));
    }

    function attr(form, submitter, name) {
        return (submitter && submitter.getAttribute(name)) || form.getAttribute(name) || undefined;
    }

    // data-confirm: yakalama aşamasında durdur, onaydan sonra aynı düğmeyle yeniden gönder.
    document.addEventListener('submit', function (e) {
        var form = e.target;
        if (!(form instanceof HTMLFormElement)) return;
        if (form.__pdConfirmed) { form.__pdConfirmed = false; return; }

        var submitter = e.submitter && e.submitter.form === form ? e.submitter : null;
        var message = attr(form, submitter, 'data-confirm');
        if (!message) return;

        e.preventDefault();
        e.stopImmediatePropagation();
        confirmDialog(message, {
            title: attr(form, submitter, 'data-confirm-title'),
            okText: attr(form, submitter, 'data-confirm-ok'),
            danger: isDanger(form, submitter, message)
        }).then(function (ok) {
            if (!ok) return;
            form.__pdConfirmed = true;
            if (typeof form.requestSubmit === 'function') {
                form.requestSubmit(submitter || undefined);
            } else {
                if (submitter && submitter.name) {
                    var hidden = document.createElement('input');
                    hidden.type = 'hidden';
                    hidden.name = submitter.name;
                    hidden.value = submitter.value;
                    form.appendChild(hidden);
                }
                form.__pdConfirmed = false;
                form.submit();
            }
        });
    }, true);

    window.PanelDialog = {
        confirm: confirmDialog,
        alert: alertDialog,
        notice: noticeDialog,
        choose: chooseDialog,
        toast: toast
    };
})();

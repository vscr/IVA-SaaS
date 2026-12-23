// 04.10.2026: rezervasyon iptal penceresi (liste ve detay ortak). Kartla ödenmişse iade sorulur; grup
// rezervasyonunda (başka açık oda varsa) "tüm grubu iptal et" seçeneği eklenir.
//
//   ReservationCancel.ask({ roomPaid, groupOpen, groupPaid, cardPaid, advice, freeUntil, terms })
//     → Promise<null | { refund: bool, wholeGroup: bool }>
//
// roomPaid: bu odanın ödenen payı (TL), groupOpen: gruptaki açık oda sayısı (bu oda dahil),
// groupPaid: grubun ödenen toplamı (TL), cardPaid: ödeme kartla mı (iade yalnız kart ödemesinde),
// advice: CancellationRefundAdvice adı, freeUntil: ücretsiz iptal son günü (gg.aa.yyyy),
// terms: dondurulmuş koşulun hatırlatması (sunucuda CancellationTermsReminder.Panel; fiyat testi H3, 24.11.2026).
// Hatırlatma her pencerenin ilk satırıdır (ödeme olsun olmasın); seçenekler ve iptal/iade davranışı değişmez.
(function () {
    'use strict';

    function money(v) {
        return '₺' + Number(v || 0).toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    // Rezervasyonda dondurulan koşula göre öneri (CancellationRefundAdvice): iade edilmez planda iade yapılmaz,
    // ücretsiz iptal süresinde tam iade, süre dolduysa kesinti otelin kararı (tam iade öne çıkarılmaz).
    function policyLine(advice, freeUntil) {
        switch (advice) {
            case 'NonRefundable':
                return 'İade edilmez plan: koşula göre iptalde iade yapılmaz.';
            case 'FreeCancellation':
                return 'Ücretsiz iptal süresi içinde' + (freeUntil ? ' (son gün ' + freeUntil + ')' : '') + ': koşula göre ödenen tutarın tamamı iade edilir.';
            case 'AfterFreeCancellation':
                return 'Ücretsiz iptal süresi doldu' + (freeUntil ? ' (son gün ' + freeUntil + ' idi)' : '') + '. Kesintiyi otel belirler; kısmi iade için yalnız iptal edip ödeme geçmişinden tutar girerek iade edin.';
            default:
                return '';
        }
    }

    // Koşulun iade öngörmediği durumda iade ikinci bir onay ister.
    function confirmAgainstPolicy(result, advice, amount) {
        if (!result || !result.refund || advice !== 'NonRefundable') return Promise.resolve(result);
        return PanelDialog.confirm('Rezervasyon iade edilmez planla alındı. Koşula rağmen ' + money(amount) + ' misafirin kartına iade edilecek. Bu işlem geri alınamaz. Devam edilsin mi?', {
            title: 'Koşula rağmen iade', okText: 'Evet, iade et', danger: true
        }).then(function (ok) { return ok ? result : null; });
    }

    function ask(o) {
        var roomPaid = o.cardPaid ? Number(o.roomPaid || 0) : 0;
        var groupPaid = o.cardPaid ? Number(o.groupPaid || 0) : 0;
        var groupOpen = Number(o.groupOpen || 0);
        var advice = o.advice || 'NotRecorded';
        // Tam iade yalnız ücretsiz iptal süresinde ya da koşul kayıtlı değilken ana seçenektir.
        var refundFirst = advice === 'FreeCancellation' || advice === 'NotRecorded';
        var policy = policyLine(advice, o.freeUntil);
        var terms = String(o.terms || '').trim();
        var title = 'Rezervasyon iptal edilsin mi?';

        if (groupOpen > 1) {
            var roomOnly = { value: 'room', text: 'Yalnız bu odayı iptal et' };
            var refunds = [];
            if (roomPaid > 0)
                refunds.push({ value: 'room-refund', text: (advice === 'NonRefundable' ? 'Koşula rağmen bu oda + iade (' : 'Bu oda + iade (') + money(roomPaid) + ')' });
            if (groupPaid > 0)
                refunds.push({ value: 'group-refund', text: (advice === 'NonRefundable' ? 'Koşula rağmen tüm grup + iade (' : 'Tüm grup + iade (') + money(groupPaid) + ')' });
            var wholeGroup = { value: 'group', text: 'Tüm grubu iptal et (' + groupOpen + ' oda)' };
            // Koşul tam iadeyi öngörüyorsa eski düzen (ana seçenek grup + iade); öngörmüyorsa iadesiz grup iptali ana seçenek.
            var choices = refundFirst
                ? [roomOnly].concat(groupPaid > 0 ? refunds : refunds.concat([wholeGroup]))
                : refunds.concat([roomOnly, wholeGroup]);
            choices.forEach(function (c, i) { c.variant = i === choices.length - 1 ? 'danger' : 'outline-danger'; });

            var lines = (terms ? [terms] : []).concat(['Bu oda ' + groupOpen + ' odalı bir grup rezervasyonunun parçası.']);
            if (policy && (roomPaid > 0 || groupPaid > 0)) lines.push(policy);
            if (roomPaid > 0) lines.push('Bu odanın kartla ödenen payı ' + money(roomPaid) + '; yalnız bu pay iade edilir, diğer odalar ödenmiş kalır.');
            if (groupPaid > 0) lines.push('Tüm grup + iade seçilirse grubun ' + money(groupPaid) + ' kart ödemesinin tamamı iade edilir.');
            return PanelDialog.choose(lines.join('\n'), { title: title, danger: true, choices: choices }).then(function (c) {
                if (!c) return null;
                var result = { refund: /refund$/.test(c), wholeGroup: c.indexOf('group') === 0 };
                return confirmAgainstPolicy(result, advice, result.wholeGroup ? groupPaid : roomPaid);
            });
        }

        if (roomPaid > 0) {
            var cancelOnly = { value: 'cancel', text: advice === 'NonRefundable' ? 'Yalnız iptal et (iadesiz)' : 'Yalnız iptal et' };
            var refund = { value: 'refund', text: advice === 'NonRefundable'
                ? 'Koşula rağmen iade et (' + money(roomPaid) + ')'
                : (advice === 'AfterFreeCancellation' ? 'İptal et + tam iade (' : 'İptal et + iade (') + money(roomPaid) + ')' };
            var single = refundFirst ? [cancelOnly, refund] : [refund, cancelOnly];
            single[0].variant = 'outline-danger';
            single[1].variant = 'danger';
            var text = (terms ? [terms] : []).concat(['Bu rezervasyonda kartla ödenmiş ' + money(roomPaid) + ' var.']);
            if (policy) text.push(policy);
            if (refundFirst) text.push('İptal ederken tutar misafirin kartına iade edilsin mi? İade daha sonra da yapılabilir.');
            else if (advice === 'NonRefundable') text.push('Gerekirse iade daha sonra ödeme geçmişinden yapılabilir.');
            return PanelDialog.choose(text.join('\n'), { title: title, danger: true, choices: single })
                .then(function (c) { return c ? { refund: c === 'refund', wholeGroup: false } : null; })
                .then(function (result) { return confirmAgainstPolicy(result, advice, roomPaid); });
        }

        // E-posta: ReservationManagementController.UpdateStatus → NotifyStatusChangedAsync; e-posta gönderimi ve
        // "iptal bildirimi" ayarı açıksa ve misafirin e-postası kayıtlıysa gider.
        return PanelDialog.confirm((terms ? terms + '\n' : '') + 'Bu rezervasyon iptal edilecek ve oda geceleri satışa açılacak. E-posta bildirimleri açıksa misafire iptal e-postası gönderilir.', { title: title, okText: 'İptal et', danger: true })
            .then(function (ok) { return ok ? { refund: false, wholeGroup: false } : null; });
    }

    window.ReservationCancel = { ask: ask };
    if (typeof document === 'undefined') return; // sayfasız test (IVA.HotelManagement.Tests/js)

    // Detay sayfasındaki iptal formu: olay devretme ile (yerinde kayıttan sonra form yenilense de çalışır).
    // Onaydan sonra requestSubmit ile gönderilir: kısmi gönderim (partial-submit.js) varsa sayfa yenilenmeden iptal edilir.
    document.addEventListener('submit', function (event) {
        var detailForm = event.target;
        // getAttribute: formda name="id" alanı var; form.id o alanı döndürür.
        if (!(detailForm instanceof HTMLFormElement) || detailForm.getAttribute('id') !== 'detailCancelForm') return;
        if (detailForm.__cancelConfirmed) { detailForm.__cancelConfirmed = false; return; }
        event.preventDefault();
        var button = detailForm.querySelector('button[type="submit"]');
        var canRefund = button.dataset.canRefund === 'true';
        ask({
            roomPaid: Number(button.dataset.roomPaid),
            groupOpen: Number(button.dataset.groupOpen),
            groupPaid: Number(button.dataset.groupPaid),
            cardPaid: canRefund,
            advice: button.dataset.refundAdvice,
            freeUntil: button.dataset.freeUntil,
            terms: button.dataset.terms
        }).then(function (choice) {
            if (!choice) return;
            detailForm.elements.refundCardPayments.value = choice.refund ? 'true' : 'false';
            detailForm.elements.cancelWholeGroup.value = choice.wholeGroup ? 'true' : 'false';
            detailForm.__cancelConfirmed = true;
            if (typeof detailForm.requestSubmit === 'function') detailForm.requestSubmit();
            else { button.disabled = true; detailForm.submit(); }
        });
    });
})();

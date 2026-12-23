using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Serilog.Context;

namespace IVA.HotelManagement.Application.Services;

public partial class PaymentManagementService
{
    private const string RefundUnknownMessage = "İadenin sonucu bilinmiyor; istek sağlayıcıya gitmiş olabilir. Yeniden iade denemeyin. Sağlayıcı/banka panelinden kontrol edip işlem geçmişinden karar verin.";
    private static PaymentRefundResultDto RefundError(int id, string message) => new() { PaymentId = id, ErrorMessage = message };

    public async Task<PaymentRefundResultDto> RefundPaymentAsync(PaymentRefundRequestDto request)
    {
        Payment payment = null!;
        PaymentRefund refund = null!;
        IPaymentService provider = null!;
        bool review = false, cancel = false;
        var error = await PaymentRefundWriteLock.RunAsync<PaymentRefundResultDto?>(_context, request.PaymentId, async () =>
        {
            payment = (await _context.Payments.Include(p => p.Reservation).SingleOrDefaultAsync(p => p.Id == request.PaymentId))!;
            if (payment == null) return RefundError(request.PaymentId, "Ödeme kaydı bulunamadı.");
            // An existing tracked Success row may predate another completed refund (Success -> Refunding -> Success).
            await _context.Entry(payment).ReloadAsync();
            await _context.Entry(payment.Reservation).ReloadAsync();
            if (request.ContextReservationId.HasValue)
            {
                var context = await _context.Reservations.AsNoTracking().SingleOrDefaultAsync(r => r.Id == request.ContextReservationId.Value);
                if (context == null || (context.Id != payment.ReservationId
                    && (!IsGroupReservation(payment.Reservation) || context.ExternalId != payment.Reservation.ExternalId)))
                    return RefundError(payment.Id, "Ödeme bu rezervasyona veya grubuna ait değil.");
            }
            if (request.Type is not ("Refund" or "Cancel" or "ReviewRefund"))
                return RefundError(payment.Id, "Geçersiz iade işlemi.");
            review = request.Type == "ReviewRefund" && payment.Status == "ReviewRequired";
            cancel = request.Type == "Cancel";
            if (request.TargetReservationId.HasValue && (cancel || request.Type == "ReviewRefund"))
                return RefundError(payment.Id, "Oda payı yalnız kısmi/tam iade için seçilebilir; ödeme iptali ve inceleme iadesi işlemin tamamını kapsar.");
            if (request.Type == "ReviewRefund" && !review)
                return RefundError(payment.Id, "Bu ödeme inceleme iadesine açık değil.");
            if (payment.Status != "Success" && !review)
                return RefundError(payment.Id, payment.Status is RefundStates.PaymentRefundUnknown or RefundStates.PaymentRefunding
                    ? "Bu ödemenin bir iadesi sonuçlanmadı; önce işlem geçmişinden karar verin."
                    : "Sadece başarılı ödemeler için iade/iptal yapılabilir.");
            if (string.IsNullOrWhiteSpace(payment.ProviderTransactionId))
                return RefundError(payment.Id, "Ödeme sağlayıcı işlem numarası bulunamadı.");
            var remaining = payment.Amount - payment.RefundedAmount;
            if (remaining <= 0) return RefundError(payment.Id, "Bu ödemenin iade edilebilir bakiyesi kalmamış.");
            if (payment.Currency is not ("TL" or "TRY") && payment.ExchangeRateToTry <= 0)
                return RefundError(payment.Id, "Ödemenin kayıtlı kuru geçerli değil; mutabakat gerekli.");
            if (cancel) request.Amount = remaining; // cancellation is always the complete remaining provider transaction
            if (request.Amount <= 0 || decimal.Round(request.Amount, 2) != request.Amount || request.Amount > remaining)
                return RefundError(payment.Id, $"İade tutarı 0'dan büyük ve {MoneyFormat.N2(remaining)} {payment.Currency} tutarını aşmamalı.");
            if (review && request.Amount != remaining)
                return RefundError(payment.Id, "İncelemedeki tahsilat yalnız tamamı için karta iade edilebilir.");
            if (!review)
            {
                var invalid = await RefundBalanceErrorAsync(payment, request.Amount, request.TargetReservationId);
                if (invalid != null) return RefundError(payment.Id, invalid);
            }
            provider = _paymentFactory.GetProviderFor(payment.ProviderAccountRef);
            if (!string.Equals(provider.ProviderName, payment.Provider, StringComparison.OrdinalIgnoreCase))
                return RefundError(payment.Id, "Ödemenin sağlayıcısı etkin sağlayıcıyla eşleşmiyor; ayarları kontrol edin.");
            request.ProviderOrderId = payment.ConversationId;
            request.Currency = payment.Currency;
            request.ConversationId = string.IsNullOrWhiteSpace(request.ConversationId) ? CreateRefundConversationId(payment.Id) : request.ConversationId;
            request.ProviderPaymentId = payment.ProviderTransactionId;
            request.ProviderPaymentTransactionId = payment.ProviderPaymentTransactionId;
            request.Reason = NormalizeReason(request.Reason);
            refund = new PaymentRefund { PaymentId = payment.Id, ReservationId = request.TargetReservationId ?? payment.ReservationId,
                Provider = payment.Provider, ProviderPaymentId = request.ProviderPaymentId,
                ProviderPaymentTransactionId = request.ProviderPaymentTransactionId, Amount = request.Amount, Currency = payment.Currency,
                Type = review ? "ReviewRefund" : request.TargetReservationId.HasValue ? "RoomRefund" : request.Type,
                Reason = Truncate(request.Reason, 30)!, Description = Truncate(request.Description, 500), Status = "Pending", CreatedBy = Truncate(request.CreatedBy, 100) };
            payment.Status = RefundStates.PaymentRefunding;
            _context.PaymentRefunds.Add(refund);
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                _context.ChangeTracker.Clear();
                return RefundError(request.PaymentId, "Bu ödeme başka bir işlemle değişti; sayfayı yenileyin.");
            }
            return null;
        });
        if (error != null) return error;

        using var logContext = LogContext.PushProperty("ConversationId", request.ConversationId);
        _logger.LogInformation("İade başlatıldı. PaymentId={PaymentId}, RefundId={RefundId}, Type={Type}, Amount={Amount}", payment.Id, refund.Id, refund.Type, refund.Amount);
        PaymentRefundResultDto result;
        try { result = cancel ? await provider.CancelAsync(request) : await provider.RefundAsync(request); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "İade sağlayıcısı yanıt vermedi. PaymentId={PaymentId}, RefundId={RefundId}", payment.Id, refund.Id);
            result = new() { OutcomeUnknown = true, Amount = request.Amount, ErrorMessage = "Sağlayıcı yanıtı alınamadı." };
        }
        try
        {
            return await PaymentRefundWriteLock.RunAsync(_context, payment.Id, async () =>
            {
                await _context.Entry(payment).ReloadAsync(); await _context.Entry(refund).ReloadAsync();
                if (payment.Status != RefundStates.PaymentRefunding || refund.Status != "Pending" || refund.ResolvedAt.HasValue)
                    return new PaymentRefundResultDto { PaymentId = payment.Id, RefundId = refund.Id, OutcomeUnknown = true, ErrorMessage = RefundUnknownMessage };
                await RefundBalancesAsync(payment, lockRows: true);
                var applied = result.Amount > 0 ? result.Amount : request.Amount;
                string? invalid = result.Success && applied != request.Amount ? "Sağlayıcının iade tutarı istekle eşleşmedi." : null;
                if (result.Success && !review)
                    invalid ??= await RefundBalanceErrorAsync(payment, applied, request.TargetReservationId);
                if (applied > payment.Amount - payment.RefundedAmount || applied <= 0)
                    invalid ??= "Sağlayıcı tutarı ödemenin kalanıyla eşleşmedi.";
                if (invalid != null)
                {
                    result.Success = false; result.OutcomeUnknown = true; result.ErrorMessage = invalid;
                    refund.Amount = applied; // preserve the reported amount for operator reconciliation, without debiting a different room
                }
                refund.ProviderPaymentId = result.ProviderPaymentId ?? request.ProviderPaymentId;
                refund.ProviderPaymentTransactionId = result.ProviderPaymentTransactionId ?? request.ProviderPaymentTransactionId;
                refund.ProviderReference = result.ProviderReference; refund.RawResponse = result.RawResponse;
                refund.ErrorMessage = Truncate(result.ErrorMessage, 500);
                if (result.OutcomeUnknown)
                {
                    refund.Status = RefundStates.Unknown; payment.Status = RefundStates.PaymentRefundUnknown;
                }
                else if (result.Success)
                {
                    refund.Status = "Success"; payment.Status = review ? "ReviewRefunded" : "Success";
                    if (!review) await ReduceRefundBalanceAsync(payment, refund, applied, request.CreatedBy);
                    ApplyRefund(payment, refund, applied, cancel);
                }
                else { refund.Status = "Failed"; payment.Status = review ? "ReviewRequired" : "Success"; }
                await _context.SaveChangesAsync();
                result.PaymentId = payment.Id; result.RefundId = refund.Id; result.Type = cancel ? "Cancel" : "Refund";
                result.Status = refund.Status; result.Amount = refund.Amount; result.Currency = payment.Currency;
                if (result.OutcomeUnknown) { result.Success = false; result.ErrorMessage = result.ProviderReference == "manual"
                    ? Infrastructure.Services.NestPay.NestPayApiClient.ManualMessage : RefundUnknownMessage; }
                return result;
            });
        }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.NpgsqlException or TimeoutException)
        {
            _context.ChangeTracker.Clear();
            _logger.LogError(ex, "Sağlayıcı sonrası iade sonucu kaydedilemedi. PaymentId={PaymentId}, RefundId={RefundId}", payment.Id, refund.Id);
            return new() { PaymentId = payment.Id, RefundId = refund.Id, OutcomeUnknown = true, Amount = request.Amount,
                Currency = request.Currency, ErrorMessage = RefundUnknownMessage };
        }
    }

    private static void ApplyRefund(Payment payment, PaymentRefund refund, decimal amount, bool cancel)
    {
        refund.Amount = amount; payment.RefundedAmount += amount;
        payment.RefundStatus = cancel ? "Cancelled" : payment.RefundedAmount >= payment.Amount ? "Refunded" : "Partial";
    }

    private sealed record RefundBalances(List<Reservation> Rows, Dictionary<int, decimal> Budgets, bool Linked);
    private async Task<RefundBalances> RefundBalancesAsync(Payment payment, bool lockRows = false)
    {
        // Refresh membership as well as monetary values; do not use a previously tracked group snapshot.
        var parent = await _context.Reservations.AsNoTracking().SingleAsync(r => r.Id == payment.ReservationId);
        var query = _context.Reservations.Where(r => r.Id == parent.Id ||
            (parent.ExternalId != null && parent.ExternalId.StartsWith(ReservationGroupKey.Prefix) && r.ExternalId == parent.ExternalId));
        var ids = await query.OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
        if (lockRows && _context.Database.IsNpgsql())
            foreach (var id in ids)
                await _context.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Reservations\" WHERE \"TenantId\" = {0} AND \"Id\" = {1} FOR UPDATE",
                    _context.CurrentTenantId, id);
        var rows = await _context.Reservations.Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).ToListAsync();
        foreach (var row in rows) await _context.Entry(row).ReloadAsync();
        var entries = await _context.PaymentEntries.AsNoTracking().Where(e => e.PaymentId == payment.Id)
            .GroupBy(e => e.ReservationId).Select(g => new { Id = g.Key, Amount = g.Sum(e => e.Amount) }).ToListAsync();
        var net = entries.ToDictionary(e => e.Id, e => e.Amount);
        var linked = entries.Count > 0;
        return new(rows, rows.ToDictionary(r => r.Id,
            r => Math.Max(0, Math.Min(r.PaidAmount, linked ? net.GetValueOrDefault(r.Id) : r.PaidAmount))), linked);
    }
    private async Task<decimal> RefundImpactTryAsync(Payment payment, decimal amount)
    {
        if (payment.Currency is "TRY" or "TL") return amount;
        var converted = decimal.Round(amount * payment.ExchangeRateToTry, 2);
        var net = await _context.PaymentEntries.Where(e => e.PaymentId == payment.Id).SumAsync(e => (decimal?)e.Amount) ?? 0;
        if (net <= 0) return converted;
        return payment.RefundedAmount + amount >= payment.Amount ? net : converted;
    }
    private async Task<string?> RefundBalanceErrorAsync(Payment payment, decimal amount, int? target)
    {
        var balances = await RefundBalancesAsync(payment);
        if (target.HasValue && (!IsGroupReservation(payment.Reservation) || !balances.Linked || !balances.Budgets.ContainsKey(target.Value)))
            return "İade hedefi aynı grupta ve bu kart ödemesine bağlı bir oda olmalı.";
        if (target.HasValue && payment.RefundedAmount + amount >= payment.Amount
            && balances.Budgets.Any(x => x.Key != target.Value && x.Value > 0))
            return "Bu işlem kart ödemesinin tamamını kapatır; diğer odaların kalan payları için grup kapsamını seçin.";
        var impact = await RefundImpactTryAsync(payment, amount);
        var budget = target.HasValue ? balances.Budgets.GetValueOrDefault(target.Value) : balances.Budgets.Values.Sum();
        return impact < 0 || impact > budget || (target.HasValue && budget == 0)
            ? "İade tutarı bu kart ödemesinin kalan oda payını aşıyor; sayfayı yenileyin." : null;
    }
    private async Task ReduceRefundBalanceAsync(Payment payment, PaymentRefund refund, decimal amount, string? actor)
    {
        var balances = await RefundBalancesAsync(payment);
        var impact = await RefundImpactTryAsync(payment, amount);
        var shares = refund.Type == "RoomRefund" ? new Dictionary<int, decimal> { [refund.ReservationId] = impact }
            : RefundAllocation.Split(impact, balances.Budgets);
        foreach (var row in balances.Rows)
            if (shares.GetValueOrDefault(row.Id) > 0)
                PaymentLedger.Record(_context, row, -shares[row.Id], PaymentEntryKind.Refund, PaymentMethods.CreditCard,
                    actor ?? PaymentLedger.SystemActor, payment.Id);
    }

    private static string? Truncate(string? value, int max) => value?.Length > max ? value[..max] : value;
    private static bool AwaitsDecision(string status, DateTime created, DateTime now) =>
        status == RefundStates.Unknown || (status == "Pending" && created < now - RefundStates.StuckAfter);

    public async Task<(bool Success, string? ErrorMessage)> ResolveRefundAsync(int refundId, bool refundApplied, string resolvedBy)
    {
        var paymentId = await _context.PaymentRefunds.AsNoTracking().Where(r => r.Id == refundId).Select(r => (int?)r.PaymentId).SingleOrDefaultAsync();
        if (!paymentId.HasValue) return (false, "Bu iade için bekleyen bir karar yok.");
        return await PaymentRefundWriteLock.RunAsync<(bool Success, string? ErrorMessage)>(_context, paymentId.Value, async () =>
        {
            var refund = await _context.PaymentRefunds.Include(r => r.Payment).ThenInclude(p => p.Reservation).SingleAsync(r => r.Id == refundId);
            await _context.Entry(refund).ReloadAsync(); await _context.Entry(refund.Payment).ReloadAsync();
            var payment = refund.Payment; var now = DateTime.UtcNow;
            if (refund.ResolvedAt.HasValue || !AwaitsDecision(refund.Status, refund.CreatedAt, now))
                return (false, "Bu iade için bekleyen bir karar yok.");
            if (payment.Status is not (RefundStates.PaymentRefundUnknown or RefundStates.PaymentRefunding))
                return (false, "Ödeme başka bir işlemle değişti; sayfayı yenileyin.");
            await RefundBalancesAsync(payment, lockRows: true);
            var actor = Truncate(string.IsNullOrWhiteSpace(resolvedBy) ? PaymentLedger.SystemActor : resolvedBy, 100);
            if (refundApplied)
            {
                if (refund.Amount <= 0 || refund.Amount > payment.Amount - payment.RefundedAmount)
                    return (false, "Kayıtlı iade tutarı ödemenin kalanını aşıyor; kaydı inceleyin.");
                if (refund.Type != "ReviewRefund")
                {
                    var invalid = await RefundBalanceErrorAsync(payment, refund.Amount, refund.Type == "RoomRefund" ? refund.ReservationId : null);
                    if (invalid != null) return (false, invalid);
                    await ReduceRefundBalanceAsync(payment, refund, refund.Amount, actor);
                }
                ApplyRefund(payment, refund, refund.Amount, IsCancelRequest(refund.Type)); refund.Status = "Success";
                refund.ErrorMessage = Truncate($"İade sağlayıcı panelinden doğrulandı ({MoneyFormat.N2(refund.Amount)} {refund.Currency}). Önceki: {refund.ErrorMessage}", 500);
            }
            else
            {
                refund.Status = "Failed";
                refund.ErrorMessage = Truncate($"Sonucu bilinmeyen iade gerçekleşmedi olarak kapatıldı ({MoneyFormat.N2(refund.Amount)} {refund.Currency}). Önceki: {refund.ErrorMessage}", 500);
            }
            payment.Status = refund.Type == "ReviewRefund" ? (refundApplied && payment.RefundedAmount >= payment.Amount ? "ReviewRefunded" : "ReviewRequired") : "Success";
            refund.ResolvedAt = now; refund.ResolvedBy = actor;
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { _context.ChangeTracker.Clear(); return (false, "Bu iade için başka bir karar kaydedildi; sayfayı yenileyin."); }
            return (true, null);
        });
    }

    private async Task<List<int>> RefundGroupIdsAsync(int reservationId)
    {
        var row = await _context.Reservations.AsNoTracking().SingleOrDefaultAsync(r => r.Id == reservationId);
        if (row == null) return [];
        return IsGroupReservation(row)
            ? await _context.Reservations.Where(r => r.ExternalId == row.ExternalId).Select(r => r.Id).ToListAsync()
            : [row.Id];
    }
    public async Task<IReadOnlyList<PaymentRefundListDto>> GetRefundHistoryAsync(int reservationId)
    {
        var ids = await RefundGroupIdsAsync(reservationId);
        var items = await _context.PaymentRefunds.AsNoTracking().Where(r => ids.Contains(r.Payment.ReservationId))
            .OrderByDescending(r => r.CreatedAt).Select(r => new PaymentRefundListDto { Id = r.Id, PaymentId = r.PaymentId,
                ReservationId = r.ReservationId, Amount = r.Amount, Currency = r.Currency, Type = r.Type, Reason = r.Reason,
                Description = r.Description, Status = r.Status, ProviderReference = r.ProviderReference, ErrorMessage = r.ErrorMessage,
                CreatedBy = r.CreatedBy, CreatedAt = r.CreatedAt, ResolvedAt = r.ResolvedAt, ResolvedBy = r.ResolvedBy }).ToListAsync();
        foreach (var item in items) item.AwaitingDecision = !item.ResolvedAt.HasValue && AwaitsDecision(item.Status, item.CreatedAt, DateTime.UtcNow);
        return items;
    }
    public async Task<IReadOnlyList<PaymentRecordDto>> GetPaymentsAsync(int reservationId)
    {
        var ids = await RefundGroupIdsAsync(reservationId);
        var payments = await _context.Payments.AsNoTracking().Where(p => ids.Contains(p.ReservationId))
            .OrderByDescending(p => p.CreatedAt).ToListAsync();
        var paymentIds = payments.Select(p => p.Id).ToList();
        var entries = await _context.PaymentEntries.AsNoTracking().Where(e => e.PaymentId != null && paymentIds.Contains(e.PaymentId.Value))
            .GroupBy(e => new { Payment = e.PaymentId!.Value, Room = e.ReservationId }).Select(g => new { g.Key.Payment, g.Key.Room, Amount = g.Sum(e => e.Amount) }).ToListAsync();
        var shares = entries.Where(x => x.Room == reservationId).ToDictionary(x => x.Payment, x => x.Amount);
        var paid = await _context.Reservations.Where(r => r.Id == reservationId).Select(r => r.PaidAmount).SingleOrDefaultAsync();
        var group = await _context.Reservations.AnyAsync(r => r.Id == reservationId && r.ExternalId != null && r.ExternalId.StartsWith(ReservationGroupKey.Prefix));
        var refundPaymentIds = await _context.PaymentRefunds.Where(r => paymentIds.Contains(r.PaymentId)).Select(r => r.PaymentId).Distinct().ToListAsync();
        return payments.Select(p => {
            var remaining = Math.Max(0, p.Amount - p.RefundedAmount);
            var roomMax = Math.Min(remaining, RefundAllocation.InPaymentCurrency(
                Math.Min(Math.Max(0, paid), Math.Max(0, shares.GetValueOrDefault(p.Id))), p.Currency is "TL" or "TRY" ? 1 : p.ExchangeRateToTry));
            if (roomMax >= remaining && entries.Any(e => e.Payment == p.Id && e.Room != reservationId && e.Amount > 0))
                roomMax = Math.Max(0, remaining - .01m);
            return new PaymentRecordDto { Id = p.Id, ReservationId = p.ReservationId, Provider = p.Provider,
            ProviderTransactionId = p.ProviderTransactionId, Amount = p.Amount, RefundedAmount = p.RefundedAmount,
            Currency = p.Currency, Status = p.Status, RefundStatus = p.RefundStatus, CreatedAt = p.CreatedAt,
            RequiresManualRefund = p.Provider == "NestPay" && _paymentFactory.GetProviderFor(p.ProviderAccountRef)
                is Infrastructure.Services.NestPay.NestPayPaymentService { RequiresManualRefund: true },
            IsGroupPayment = group, ExchangeRateToTry = p.ExchangeRateToTry,
            CanReconcileReview = ReviewIdentity(p) && !refundPaymentIds.Contains(p.Id) && !entries.Any(e => e.Payment == p.Id),
            RoomRefundableAmount = group ? roomMax : 0 }; }).ToList();
    }
}

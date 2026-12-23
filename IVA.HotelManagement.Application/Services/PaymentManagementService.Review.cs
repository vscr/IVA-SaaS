using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

public partial class PaymentManagementService
{
    private static bool ReviewIdentity(Payment p) => (p.Provider == "Iyzico" || p.Provider == "NestPay" && p.Currency == "TRY") && p.Status == "ReviewRequired"
        && !string.IsNullOrWhiteSpace(p.ProviderTransactionId) && p.ProviderTransactionId.Length <= 100
        && !string.IsNullOrWhiteSpace(p.ConversationId) && p.ConversationId.Length <= 100
        && p.Currency is "TRY" or "USD" or "EUR" && p.Amount > 0 && decimal.Round(p.Amount, 2) == p.Amount && p.RefundedAmount == 0
        && p.RefundStatus == "None" && p.ExchangeRateToTry > 0;

    private async Task<bool> ReviewIsUncreditedAsync(Payment p) => ReviewIdentity(p)
        && !await _context.PaymentRefunds.AnyAsync(r => r.PaymentId == p.Id)
        && !await _context.PaymentEntries.AnyAsync(e => e.PaymentId == p.Id);

    public async Task<(bool Success, string? ErrorMessage)> ReconcileReviewRequiredAsync(int paymentId, int reservationId, string actor)
    {
        const string unavailable = "Bu ödeme yeniden doğrulanabilir durumda değil. İade veya önceki tahsilat kaydı varsa ayrıca mutabakat gerekir.";
        if (_context.CurrentTenantId == Guid.Empty || paymentId <= 0 || reservationId <= 0) return (false, unavailable);
        var ids = await RefundGroupIdsAsync(reservationId);
        var before = await _context.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.Id == paymentId && ids.Contains(p.ReservationId));
        if (before == null) return (false, "Ödeme bu rezervasyona veya grubuna ait değil.");
        if (before.Status == "Success") return (true, null); // replay: no query or second credit
        if (!await ReviewIsUncreditedAsync(before)) return (false, unavailable);
        var provider = _paymentFactory.GetProviderFor(before.ProviderAccountRef);
        if (provider.ProviderName != before.Provider) return (false, "Etkin sağlayıcı ödeme kaydıyla eşleşmiyor.");
        PaymentResultDto result;
        try { result = before.Provider == "NestPay"
            ? await provider.QueryStatusAsync(before.ConversationId)
            : await provider.VerifyByPaymentIdAsync(before.ProviderTransactionId!, before.ConversationId); }
        catch (Exception ex)
        {
            _logger.LogWarning("İnceleme ödeme sorgusu tamamlanamadı. PaymentId={PaymentId}, ErrorType={ErrorType}", paymentId, ex.GetType().Name);
            return (false, "Sağlayıcı sorgusu tamamlanamadı; ödeme incelemede kaldı. Yeniden ödeme veya iade başlatılmadı.");
        }
        // Provider READ is outside every DB transaction. Parallel reads are safe: final credit is serialized.
        if (!MatchesReviewResult(before, result)) return (false, "Sağlayıcı sonucu kayıtla eşleşmedi veya henüz onaylanmadı; ödeme incelemede kaldı.");
        try
        {
            return await PaymentRefundWriteLock.RunAsync<(bool Success, string? ErrorMessage)>(_context, paymentId, async () =>
            {
                var payment = await _context.Payments.SingleAsync(p => p.Id == paymentId);
                await _context.Entry(payment).ReloadAsync();
                var currentIds = await RefundGroupIdsAsync(reservationId);
                if (!currentIds.Contains(payment.ReservationId) || !ids.Order().SequenceEqual(currentIds.Order()))
                    return (false, "Rezervasyonun grubu değişmiş; sayfayı yenileyip yeniden doğrulayın.");
                if (payment.Status == "Success") return (true, null);
                if (!await ReviewIsUncreditedAsync(payment) || !MatchesReviewResult(payment, result)) return (false, unavailable);
                if (await _context.Payments.AnyAsync(p => p.Id != payment.Id && p.Provider == payment.Provider
                    && p.ProviderTransactionId == result.ProviderTransactionId)) return (false, "Sağlayıcı işlemi daha önce kaydedilmiş.");
                // Same ordered reservation row locks as refunds; refresh values after intervening cash/status edits.
                var groupIds = await RefundGroupIdsAsync(payment.ReservationId);
                if (_context.Database.IsNpgsql())
                    foreach (var id in groupIds.Order())
                        await _context.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Reservations\" WHERE \"TenantId\" = {0} AND \"Id\" = {1} FOR UPDATE",
                            _context.CurrentTenantId, id);
                foreach (var row in await _context.Reservations.Where(r => groupIds.Contains(r.Id)).ToListAsync())
                    await _context.Entry(row).ReloadAsync();
                var lockedGroup = await RefundGroupIdsAsync(payment.ReservationId);
                if (!ids.Order().SequenceEqual(lockedGroup.Order()) || !(await RefundGroupIdsAsync(reservationId)).Contains(payment.ReservationId))
                    return (false, "Rezervasyonun grubu değişmiş; sayfayı yenileyip yeniden doğrulayın.");
                var applied = await ApplyVerifiedPaymentAsync(payment, result, string.IsNullOrWhiteSpace(actor) ? PaymentLedger.SystemActor : actor, ids);
                _logger.LogInformation("İnceleme ödeme uzlaştırması. PaymentId={PaymentId}, Applied={Applied}", paymentId, applied.Success);
                return (applied.Success, applied.ErrorMessage);
            });
        }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.NpgsqlException or TimeoutException)
        {
            _context.ChangeTracker.Clear();
            _logger.LogWarning("İnceleme ödeme sonucu kaydedilemedi. PaymentId={PaymentId}, ErrorType={ErrorType}", paymentId, ex.GetType().Name);
            return (false, "Sonuç kaydedilemedi. Güncel durumu yenileyip yeniden doğrulayın; yeni ödeme veya iade başlatılmadı.");
        }
    }

    private static bool MatchesReviewResult(Payment payment, PaymentResultDto result) =>
        result.Success && result.SignatureVerified && result.ProviderTransactionId == payment.ProviderTransactionId
        && result.ConversationId == payment.ConversationId && result.BasketId == payment.ConversationId
        && result.Currency == payment.Currency && result.BasketAmount == payment.Amount && result.PaidAmount >= payment.Amount
        && (payment.Provider != "NestPay" || result.PaidAmount == payment.Amount)
        && (string.IsNullOrWhiteSpace(payment.ProviderPaymentTransactionId)
            || result.ProviderPaymentTransactionId == payment.ProviderPaymentTransactionId);
}

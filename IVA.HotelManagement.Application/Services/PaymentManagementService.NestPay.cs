using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

public partial class PaymentManagementService
{
    public async Task<(bool Success, string? ErrorMessage, int ReservationId, string? AccessToken)> CompleteFormPaymentAsync(
        string token, string conversationId, IReadOnlyDictionary<string, string?> fields)
    {
        const string invalid = "Ödeme bildirimi doğrulanamadı.";
        if (_context.CurrentTenantId == Guid.Empty || string.IsNullOrWhiteSpace(conversationId) || conversationId.Length > 64
            || string.IsNullOrWhiteSpace(token) || token.Length > 2048)
            return (false, invalid, 0, null);
        var payment = await _context.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.ConversationId == conversationId);
        if (payment == null || payment.Provider != PaymentProviders.NestPayName
            || payment.ProviderAccountRef?.StartsWith(PaymentProviders.NestPayAccountPrefix, StringComparison.Ordinal) != true
            || !PaymentVerification.MatchesToken(payment.CheckoutTokenHash, token))
            return (false, invalid, 0, null);

        var provider = _paymentFactory.GetProviderFor(payment.ProviderAccountRef);
        if (provider.ProviderName != payment.Provider) return (false, invalid, 0, null);
        PaymentResultDto result;
        try { result = await provider.VerifyCallbackAsync(fields, payment); }
        catch (Exception ex)
        {
            _logger.LogWarning("NestPay dönüşü doğrulanamadı. PaymentId={PaymentId}, ErrorType={ErrorType}", payment.Id, ex.GetType().Name);
            return (false, invalid, 0, null);
        }
        // This gate precedes every write, including replay processing and ReviewRequired.
        if (!result.SignatureVerified) return (false, invalid, 0, null);

        // With API credentials a second, read-only confirmation is mandatory (always required for live).
        // Neither unavailable nor contradictory ORDERSTATUS can approve the callback.
        if (result.Success && provider is NestPayPaymentService { HasApiCredentials: true })
        {
            try
            {
                var queried = await provider.QueryStatusAsync(payment.ConversationId);
                if (!MatchesNestPayResult(payment, queried) || queried.ProviderTransactionId != result.ProviderTransactionId)
                    result.Success = false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("NestPay sorgusu tamamlanamadı. PaymentId={PaymentId}, ErrorType={ErrorType}", payment.Id, ex.GetType().Name);
                result.Success = false;
            }
        }

        var outcome = await PaymentRefundWriteLock.RunAsync<(bool Success, string? ErrorMessage, int ReservationId, string? ExtraIds)>(
            _context, payment.Id, async () =>
        {
            payment = await _context.Payments.SingleAsync(p => p.Id == payment.Id);
            await _context.Entry(payment).ReloadAsync();
            if (payment.Status == "Success") return await CompletedResult(payment);
            if (payment.Status != "Pending") return (false, "Ödeme inceleme bekliyor.", payment.ReservationId, null);
            var classification = NestPayCallbackClassification.Classify(fields, MatchesNestPayResult(payment, result));
            // Like Iyzico, a definite rejection leaves Pending untouched: retry is allowed and the session expires normally.
            if (classification == NestPayCallbackOutcome.Failed)
                return (false, "Ödeme alınamadı. Lütfen tekrar deneyin.", payment.ReservationId, null);
            // A transaction id cannot be reused even by another order signed with the same store key.
            if (!string.IsNullOrWhiteSpace(result.ProviderTransactionId)
                && await _context.Payments.AnyAsync(p => p.Id != payment.Id && p.Provider == payment.Provider
                    && p.ProviderTransactionId == result.ProviderTransactionId))
                return (false, "Sağlayıcı işlemi daha önce kaydedilmiş.", payment.ReservationId, null);
            if (classification == NestPayCallbackOutcome.ReviewRequired)
                return await RequireReview(payment.Id, result);

            var ids = await RefundGroupIdsAsync(payment.ReservationId);
            if (_context.Database.IsNpgsql())
                foreach (var id in ids.Order())
                    await _context.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Reservations\" WHERE \"TenantId\" = {0} AND \"Id\" = {1} FOR UPDATE",
                        _context.CurrentTenantId, id);
            foreach (var row in await _context.Reservations.Where(r => ids.Contains(r.Id)).ToListAsync())
                await _context.Entry(row).ReloadAsync();
            return await ApplyVerifiedPaymentAsync(payment, result, PaymentLedger.OnlineActor, ids);
        });
        var accessToken = outcome.ReservationId == 0 ? null : await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == outcome.ReservationId).Select(r => r.GuestAccessToken).SingleOrDefaultAsync();
        return (outcome.Success, outcome.ErrorMessage, outcome.ReservationId, accessToken);
    }

    private static bool MatchesNestPayResult(Core.Entities.Payment payment, PaymentResultDto result) =>
        result.SignatureVerified && result.Success && result.ConversationId == payment.ConversationId
        && result.BasketId == payment.ConversationId && payment.Currency == "TRY" && result.Currency == payment.Currency
        && result.BasketAmount == payment.Amount && result.PaidAmount == payment.Amount
        && !string.IsNullOrWhiteSpace(result.ProviderTransactionId) && result.ProviderTransactionId.Length <= 100;
}

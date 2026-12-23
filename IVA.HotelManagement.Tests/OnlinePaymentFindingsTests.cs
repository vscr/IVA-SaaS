using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Prova online ödeme testi (03.11.2026) bulguları: terk edilen kart oturumu (B2) ve iptal penceresinin iade önerisi (B3).
public sealed class OnlinePaymentFindingsTests
{
    [Fact]
    public void Pending_card_session_counts_as_abandoned_after_its_lifetime_only()
    {
        var created = new DateTime(2026, 11, 3, 18, 8, 0, DateTimeKind.Utc);
        Assert.False(CardPaymentSession.IsAbandoned("Pending", created, created.AddMinutes(29)));
        Assert.True(CardPaymentSession.IsAbandoned("Pending", created, created.AddMinutes(30)));
        Assert.True(CardPaymentSession.IsAbandoned("Pending", created, created.AddHours(3)));
        // Yalnız sonuçlanmamış deneme; başarılı, incelemedeki ya da reddedilen kayıt etiket değiştirmez.
        Assert.False(CardPaymentSession.IsAbandoned("Success", created, created.AddHours(3)));
        Assert.False(CardPaymentSession.IsAbandoned("ReviewRequired", created, created.AddHours(3)));
        Assert.False(CardPaymentSession.IsAbandoned("Failed", created, created.AddHours(3)));
        Assert.Equal(TimeSpan.FromMinutes(30), IVA.HotelManagement.Infrastructure.Services.ReservationExpiryGuard.OpenSessionLifetime);
    }

    [Theory]
    [InlineData(true, "2026-11-10", "2026-11-04", CancellationRefundAdvice.NonRefundable)]
    [InlineData(true, null, "2026-11-04", CancellationRefundAdvice.NonRefundable)]
    [InlineData(false, null, "2026-11-04", CancellationRefundAdvice.NotRecorded)]
    [InlineData(false, "2026-11-10", "2026-11-04", CancellationRefundAdvice.FreeCancellation)]
    [InlineData(false, "2026-11-04", "2026-11-04", CancellationRefundAdvice.FreeCancellation)]
    [InlineData(false, "2026-11-03", "2026-11-04", CancellationRefundAdvice.AfterFreeCancellation)]
    public void Cancel_dialog_advice_follows_the_frozen_policy(bool nonRefundable, string? freeUntil, string today, CancellationRefundAdvice expected)
    {
        DateTime? until = freeUntil == null ? null : DateTime.Parse(freeUntil, System.Globalization.CultureInfo.InvariantCulture);
        var hotelNow = DateTime.Parse(today, System.Globalization.CultureInfo.InvariantCulture).AddHours(23).AddMinutes(30);
        Assert.Equal(expected, CancellationRefundAdvices.Resolve(nonRefundable, until, hotelNow));
    }
}

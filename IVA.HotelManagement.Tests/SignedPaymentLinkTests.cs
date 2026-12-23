using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class SignedPaymentLinkTests
{
    [Fact]
    public void TokenBindsTenantReservationAmountAndLifetime()
    {
        var provider = DataProtectionProvider.Create("iva-saas-payment-test");
        var tenant = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var token = SignedPaymentLink.Create(provider, tenant, 42, 79.25m, now);

        Assert.Equal(79.25m, SignedPaymentLink.Read(provider, tenant, 42, token, now.AddMinutes(1)));
        Assert.Null(SignedPaymentLink.Read(provider, Guid.NewGuid(), 42, token, now));
        Assert.Null(SignedPaymentLink.Read(provider, tenant, 43, token, now));
        Assert.Null(SignedPaymentLink.Read(provider, tenant, 42, token + "x", now));
        Assert.Null(SignedPaymentLink.Read(provider, tenant, 42, token, now.AddDays(60)));
        Assert.Null(SignedPaymentLink.Read(provider, tenant, 42, token, now.AddSeconds(-1)));
        Assert.False(SignedPaymentLink.ValidAmount(0.99m));
        Assert.False(SignedPaymentLink.ValidAmount(1.001m));
        var usd = SignedPaymentLink.Create(provider, tenant, 42, 5.25m, now, "USD");
        Assert.Equal(5.25m, SignedPaymentLink.Read(provider, tenant, 42, usd, now, "USD"));
        Assert.Null(SignedPaymentLink.Read(provider, tenant, 42, usd, now, "TRY"));
        Assert.Null(SignedPaymentLink.Read(provider, tenant, 42, token, now, "USD"));
        var oldTryPayload = $"{tenant:N}|42|79.25|{now.ToUnixTimeSeconds()}";
        var oldTryToken = provider.CreateProtector("IVA.SaaS.PaymentLink.v1").Protect(oldTryPayload);
        Assert.Equal(79.25m, SignedPaymentLink.Read(provider, tenant, 42, oldTryToken, now));
    }
}

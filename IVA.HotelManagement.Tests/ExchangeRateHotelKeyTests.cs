using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Otel bazlı ExchangeRate-API anahtarı (docs/EXCHANGE_RATES_PLATFORM.md): şifreli saklama, maskeleme, otel ayrımı (A'nın anahtarı
// B'de kullanılamaz), eski düz metin anahtarın kayıtta silinmesi. Sağlayıcıya gidilmez.
public sealed class ExchangeRateHotelKeyTests
{
    private const string KeyA = "aaaa0123456789abcdef1234";
    private const string KeyB = "bbbb0123456789abcdef5678";

    [Fact]
    public async Task Anahtar_otel_bazli_sifrelenir_baska_otel_okuyamaz_ve_kopya_cozulmez()
    {
        var (options, a, b) = await TwoTenantsAsync();
        var protection = new EphemeralDataProtectionProvider();
        await using var dbA = new ApplicationDbContext(options, new TestTenant(a));
        await using var dbB = new ApplicationDbContext(options, new TestTenant(b));
        var storeA = new TenantExchangeRateKeyStore(dbA, new TenantSensitiveDataProtector(dbA, protection));
        var storeB = new TenantExchangeRateKeyStore(dbB, new TenantSensitiveDataProtector(dbB, protection));

        Assert.False(await storeA.HasKeyAsync());
        Assert.False((await storeA.GetInfoAsync()).Saved);
        await Assert.ThrowsAsync<ArgumentException>(() => storeA.SaveAsync("kısa"));

        await storeA.SaveAsync(" " + KeyA + " ");
        Assert.True(await storeA.HasKeyAsync());
        Assert.Equal(KeyA, await storeA.GetApiKeyAsync());
        var info = await storeA.GetInfoAsync();
        Assert.Equal((true, false, "1234"), (info.Saved, info.Unreadable, info.Ending));
        Assert.NotNull(info.SavedAtUtc);
        var row = await dbA.TenantIntegrationCredentials.AsNoTracking().SingleAsync(c => c.Section == TenantExchangeRateKeyStore.Section);
        Assert.Equal("ExchangeRateApi", row.Section);
        Assert.DoesNotContain(KeyA, row.ProtectedPayload);
        Assert.StartsWith(TenantSensitiveDataProtector.Prefix, row.ProtectedPayload);

        // B'nin kaydı yok: A'nın anahtarı görünmez.
        Assert.False(await storeB.HasKeyAsync());
        Assert.Null(await storeB.GetApiKeyAsync());

        // A'nın şifreli değeri B'ye kopyalansa da çözülmez (amaç anahtarında otel kimliği var): B'de anahtar kullanılamaz.
        dbB.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = TenantExchangeRateKeyStore.Section, ProtectedPayload = row.ProtectedPayload });
        await dbB.SaveChangesAsync();
        Assert.Null(await storeB.GetApiKeyAsync());
        Assert.True((await storeB.GetInfoAsync()).Unreadable);

        // Google Vision kaydı ile karışmaz (ayrı bölüm ve amaç).
        Assert.Null(await new TenantVisionKeyStore(dbA, new TenantSensitiveDataProtector(dbA, protection)).GetApiKeyAsync());

        // Değiştir ve kaldır.
        await storeA.SaveAsync(KeyB);
        Assert.Equal(KeyB, await storeA.GetApiKeyAsync());
        Assert.Equal(1, await dbA.TenantIntegrationCredentials.CountAsync(c => c.Section == TenantExchangeRateKeyStore.Section));
        Assert.True(await storeA.RemoveAsync());
        Assert.False(await storeA.RemoveAsync());
        Assert.Null(await storeA.GetApiKeyAsync());
        Assert.False(await storeA.HasKeyAsync());
    }

    [Fact]
    public async Task Kayit_otelin_eski_duz_metin_anahtarini_siler_baska_otelinkine_dokunmaz()
    {
        var (options, a, b) = await TwoTenantsAsync();
        var protection = new EphemeralDataProtectionProvider();
        await using var dbA = new ApplicationDbContext(options, new TestTenant(a));
        await using var dbB = new ApplicationDbContext(options, new TestTenant(b));
        dbA.SiteSettings.Add(new SiteSetting { Key = ExchangeRateApiKey.LegacyTenantSettingKey, Value = "legacy-plain-key-a" });
        dbB.SiteSettings.Add(new SiteSetting { Key = ExchangeRateApiKey.LegacyTenantSettingKey, Value = "legacy-plain-key-b" });
        await dbA.SaveChangesAsync();
        await dbB.SaveChangesAsync();
        var storeA = new TenantExchangeRateKeyStore(dbA, new TenantSensitiveDataProtector(dbA, protection));
        var storeB = new TenantExchangeRateKeyStore(dbB, new TenantSensitiveDataProtector(dbB, protection));
        Assert.True(await storeA.HasLegacyKeyAsync());

        await storeA.SaveAsync(KeyA);
        Assert.False(await storeA.HasLegacyKeyAsync());
        Assert.False(await dbA.SiteSettings.AnyAsync(s => s.Key == ExchangeRateApiKey.LegacyTenantSettingKey));
        Assert.True(await storeB.HasLegacyKeyAsync());
        Assert.Equal("legacy-plain-key-b", await dbB.SiteSettings.Where(s => s.Key == ExchangeRateApiKey.LegacyTenantSettingKey)
            .Select(s => s.Value).SingleAsync());
    }

    // ---------- yardımcılar ----------

    private static async Task<(DbContextOptions<ApplicationDbContext>, Guid, Guid)> TwoTenantsAsync()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        platform.Tenants.AddRange(new Tenant { Id = a, Slug = "fx-a", Name = "A", IsActive = true },
            new Tenant { Id = b, Slug = "fx-b", Name = "B", IsActive = true });
        await platform.SaveChangesAsync();
        return (options, a, b);
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }
}

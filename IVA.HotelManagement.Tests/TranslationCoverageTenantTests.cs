using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage T3e (SaaS eki): diller platform genelinde ortak, oda/arayüz çevirileri otele ait. Bir otelin çevirisi başka
// otelin kapsamını doldurmaz; her otel kendi odalarını ve anahtarlarını sayar.
public sealed class TranslationCoverageTenantTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Coverage_counts_only_the_hotels_own_rooms_and_translations()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "cov-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "cov-b", Name = "B", IsActive = true });
            var tr = await platform.Languages.FirstOrDefaultAsync(l => l.Code == "tr")
                ?? platform.Languages.Add(new Language { Code = "tr", Name = "Türkçe", IsActive = true, IsDefault = true, DisplayOrder = 1 }).Entity;
            var en = await platform.Languages.FirstOrDefaultAsync(l => l.Code == "en")
                ?? platform.Languages.Add(new Language { Code = "en", Name = "İngilizce", IsActive = true, DisplayOrder = 2 }).Entity;
            en.IsActive = true;
            await platform.SaveChangesAsync();

            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = new Room { RoomCode = "A1", Name = "Oda A", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
                hotelA.Rooms.Add(room);
                await hotelA.SaveChangesAsync();
                hotelA.RoomTranslations.Add(new RoomTranslation { RoomId = room.Id, LanguageId = en.Id, Name = "Room A", Description = "Sea view." });
                hotelA.Translations.Add(new Translation { LanguageId = en.Id, Key = "nav.home", Value = "Home", Section = "nav" });
                await hotelA.SaveChangesAsync();
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                hotelB.Rooms.AddRange(
                    new Room { RoomCode = "B1", Name = "Oda B1", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true },
                    new Room { RoomCode = "B2", Name = "Oda B2", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true });
                hotelB.Translations.Add(new Translation { LanguageId = tr.Id, Key = "nav.home", Value = "Ana Sayfa", Section = "nav" });
                await hotelB.SaveChangesAsync();
            }

            (int Done, int Total) Rooms(List<Core.Helpers.LanguageCoverage> c) =>
                c.Single(x => x.LanguageCode == "en").Items.Single(i => i.Label == "Oda metinleri") is var item ? (item.Done, item.Total) : default;
            (int Done, int Total) Ui(List<Core.Helpers.LanguageCoverage> c) =>
                c.Single(x => x.LanguageCode == "en").Items.Single(i => i.Label == "Arayüz metinleri") is var item ? (item.Done, item.Total) : default;

            await using var readA = new ApplicationDbContext(options, new TestTenant(a));
            var coverageA = await new TranslationCoverageService(readA, new Settings()).GetCoverageAsync();
            Assert.Equal((1, 1), Rooms(coverageA));
            Assert.Equal((1, 1), Ui(coverageA));

            await using var readB = new ApplicationDbContext(options, new TestTenant(b));
            var coverageB = await new TranslationCoverageService(readB, new Settings()).GetCoverageAsync();
            Assert.Equal((0, 2), Rooms(coverageB));
            Assert.Equal((0, 1), Ui(coverageB));
            Assert.Contains(coverageB.Single(x => x.LanguageCode == "en").GateMissing, i => i.Label == "Oda metinleri");
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed class Settings : ISiteSettingService
    {
        public Task<string?> GetValueAsync(string key) => Task.FromResult<string?>(null);
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>());
        public Task SetValueAsync(string key, string? value) => Task.CompletedTask;
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}

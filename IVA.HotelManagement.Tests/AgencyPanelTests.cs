extern alias WebHost;
using System.Reflection;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using AgencyController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.AgencyController;
using AgencyPageModel = WebHost::IVA.HotelManagement.Web.Models.AgencyPageModel;
using RequireModuleAttribute = WebHost::IVA.HotelManagement.Web.Infrastructure.RequireModuleAttribute;
using RequirePermissionAttribute = WebHost::IVA.HotelManagement.Web.Infrastructure.RequirePermissionAttribute;

namespace IVA.HotelManagement.Tests;

// Acente A-a (16.11.2026, Acente-Sayfalari-Tasarim §7): tek "Acenteler" sayfasının servis kuralları.
//   • Ekstre: onay bekleyen talep yok; kısmi ödemede kalan = tutar − ödenen; iptalde tutar elde kalan tahsilat, kalan 0;
//     tahsilat/iade tarihleri tahsilat defterinden; dönem giriş tarihine göre; başka acente karışmaz.
//   • Liste özeti: açık bakiye ekstreyle aynı kural; rezervasyon/bekleyen/kullanıcı sayısı.
//   • Onay bölümü yalnız acente talebi (havale bekleyen web rezervasyonu yok); talep notundan yapan kişi ve not ayrılır.
//   • Rezervasyonu olan acente silinmez (pasife alınır); yeni acente ilk kullanıcıyla tek adımda.
//   • Yetki matrisi: sayfa reservations.edit; ekleme/düzenleme/kullanıcı/fiyat yalnız Admin; Staff rolü sınıfta yok.
// HTTP turu (eski adresler, sürüm, red, kiracı ayrımı) AgencyPanelHttpTests'te.
public sealed class AgencyPanelTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTime Day = DateTime.Today.AddDays(20);

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options, new Scope(Tenant));

    private static AgencyService Service(ApplicationDbContext db) => new(db,
        new BlockedDateService(db, new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Scope(Tenant))),
        new SubscriptionServiceTests.Frozen(DateTimeOffset.UtcNow));

    private sealed record Seeded(Agency Agency, Agency Other, Reservation Pending, Reservation Partial, Reservation Cancelled,
        Reservation OutOfPeriod, Reservation Web, Reservation OtherAgency);

    private static async Task<Seeded> SeedAsync(ApplicationDbContext db)
    {
        var room = new Room { Name = "Synthetic room", RoomCode = "101", BasePrice = 1000, Capacity = 4, BaseGuestCount = 2, IsActive = true };
        var agency = new Agency { Name = "Synthetic agency", IsActive = true, CanCreateConfirmedReservations = true };
        agency.Users.Add(new AgencyUser { Name = "Agent one", Phone = "0000000101", IsActive = true });
        agency.Users.Add(new AgencyUser { Name = "Agent two", Phone = "0000000102", IsActive = true });
        var other = new Agency { Name = "Other agency", IsActive = false };
        Reservation Row(Agency? a, string guest, DateTime checkIn, ReservationStatus status, decimal total, decimal paid, string? notes = null) => new()
        {
            Room = room, Agency = a, GuestName = guest, GuestCount = 2, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2),
            Status = status, Source = a == null ? ReservationSources.Direct : ReservationSources.Agency,
            PaymentMethod = a == null ? PaymentMethods.BankTransfer : PaymentMethods.Cash, TotalPrice = total, PaidAmount = paid, Notes = notes
        };
        var pending = Row(agency, "Pending guest", Day.AddDays(1), ReservationStatus.Pending, 900, 0,
            "Acente rezervasyonu: Synthetic agency — Yapan: Agent one (0000000101) — Geç giriş yapacaklar");
        var partial = Row(agency, "Partial guest", Day, ReservationStatus.Confirmed, 3000, 800);
        var cancelled = Row(agency, "Cancelled guest", Day.AddDays(5), ReservationStatus.Cancelled, 2000, 300);
        var outOfPeriod = Row(agency, "Later guest", Day.AddDays(90), ReservationStatus.Confirmed, 500, 0);
        var web = Row(null, "Web guest", Day.AddDays(3), ReservationStatus.Pending, 1000, 0);
        var otherRow = Row(other, "Other guest", Day.AddDays(2), ReservationStatus.Confirmed, 7000, 0);
        db.AddRange(room, agency, other, pending, partial, cancelled, outOfPeriod, web, otherRow);
        await db.SaveChangesAsync();
        db.PaymentEntries.AddRange(
            new PaymentEntry { ReservationId = partial.Id, Date = Day.AddDays(-3), Amount = 1000, Kind = PaymentEntryKind.Collection },
            new PaymentEntry { ReservationId = partial.Id, Date = Day.AddDays(-1), Amount = -200, Kind = PaymentEntryKind.Refund },
            new PaymentEntry { ReservationId = cancelled.Id, Date = Day.AddDays(-2), Amount = 300, Kind = PaymentEntryKind.Collection });
        await db.SaveChangesAsync();
        return new(agency, other, pending, partial, cancelled, outOfPeriod, web, otherRow);
    }

    [Fact]
    public async Task StatementCoversPartialPaymentCancellationRefundAndPeriod()
    {
        await using var db = Db();
        var s = await SeedAsync(db);
        var statement = await Service(db).GetStatementAsync(s.Agency.Id, Day.AddDays(-1), Day.AddDays(30));

        Assert.NotNull(statement);
        // Onay bekleyen talep, dönem dışı ve başka acentenin kaydı ekstrede yok.
        Assert.Equal(new[] { s.Partial.Id, s.Cancelled.Id }, statement!.Rows.Select(r => r.ReservationId));
        var partial = statement.Rows[0];
        Assert.Equal((3000m, 800m, 2200m), (partial.Amount, partial.Paid, partial.Remaining));
        // Tahsilat ve iade tarihleri defterden, tarih sırasıyla.
        Assert.Equal(new[] { (Day.AddDays(-3), 1000m, PaymentEntryKind.Collection), (Day.AddDays(-1), -200m, PaymentEntryKind.Refund) },
            partial.Payments.Select(p => (p.Date, p.Amount, p.Kind)));
        var cancelled = statement.Rows[1];
        Assert.Equal((300m, 300m, 0m), (cancelled.Amount, cancelled.Paid, cancelled.Remaining));
        Assert.Equal((3300m, 1100m, 2200m), (statement.TotalAmount, statement.TotalPaid, statement.TotalRemaining));

        Assert.Null(await Service(db).GetStatementAsync(9999, Day, Day));
        Assert.False(AgencyStatementRules.Billable(ReservationStatus.Pending));
        Assert.True(AgencyStatementRules.Billable(ReservationStatus.CheckedOut));
        Assert.Equal((0m, 0m), AgencyStatementRules.Amounts(ReservationStatus.Cancelled, 1500, 0));
    }

    [Fact]
    public async Task ListSummaryUsesStatementBalanceRuleAndCounts()
    {
        await using var db = Db();
        var s = await SeedAsync(db);
        var list = await Service(db).GetSummariesAsync();

        Assert.Equal(new[] { "Other agency", "Synthetic agency" }, list.Select(a => a.Name));
        var mine = list.Single(a => a.Id == s.Agency.Id);
        Assert.Equal(2, mine.UserCount);
        Assert.Equal(4, mine.ReservationCount);
        Assert.Equal(1, mine.PendingCount);
        Assert.True(mine.CanCreateConfirmedReservations);
        Assert.NotNull(mine.LastReservationAt);
        // 2200 (kısmi) + 500 (dönem dışı); beklemede ve iptal bakiye doğurmaz.
        Assert.Equal(2700m, mine.OpenBalance);
        var other = list.Single(a => a.Id == s.Other.Id);
        Assert.False(other.IsActive);
        Assert.Equal(7000m, other.OpenBalance);
        Assert.Equal(0, other.UserCount);
    }

    [Fact]
    public async Task ApprovalSectionListsOnlyAgencyRequestsAndSplitsAgentAndNote()
    {
        await using var db = Db();
        var s = await SeedAsync(db);
        var service = Service(db);

        Assert.Equal(1, await service.CountPendingRequestsAsync());
        var request = Assert.Single(await service.GetPendingRequestsAsync());
        Assert.Equal(s.Pending.Id, request.Id);
        Assert.Equal("Synthetic agency", request.AgencyName);
        Assert.Equal("Agent one (0000000101)", request.AgentName);
        Assert.Equal("Geç giriş yapacaklar", request.AgencyNote);
        Assert.Equal(2, request.Nights);

        Assert.Equal<(string?, string?)>((null, "Saat değişti"), AgencyRequestNote.Parse("Acente güncellemesi — Saat değişti"));
        Assert.Equal<(string?, string?)>((null, "Not"), AgencyRequestNote.Parse("Acente rezervasyonu: Synthetic agency — Not", "Synthetic agency"));
        Assert.Equal<(string?, string?)>((null, null), AgencyRequestNote.Parse("Acente rezervasyonu: Synthetic agency", "Synthetic agency"));
        Assert.Equal<(string?, string?)>(("Ali", null), AgencyRequestNote.Parse("Acente rezervasyonu: A — Yapan: Ali"));
        Assert.Equal<(string?, string?)>((null, "Serbest not"), AgencyRequestNote.Parse("Serbest not"));
    }

    [Fact]
    public async Task DrawerReservationGroupsSplitUpcomingPastAndCancelled()
    {
        await using var db = Db();
        var s = await SeedAsync(db);
        var groups = await Service(db).GetPanelReservationsAsync(s.Agency.Id, Day.AddDays(3));

        Assert.Equal(new[] { s.Pending.Id, s.OutOfPeriod.Id }, groups.Upcoming.Select(r => r.Id));
        Assert.Equal(new[] { s.Partial.Id }, groups.Past.Select(r => r.Id));
        Assert.Equal(new[] { s.Cancelled.Id }, groups.Cancelled.Select(r => r.Id));
        Assert.Equal((1, 1), (groups.PastTotal, groups.CancelledTotal));
        Assert.Equal(4, await Service(db).CountReservationsAsync(s.Agency.Id));
    }

    [Fact]
    public async Task AgencyWithReservationsIsNotDeletedButEmptyAgencyIs()
    {
        await using var db = Db();
        var s = await SeedAsync(db);
        var empty = new Agency { Name = "Empty agency" };
        db.Agencies.Add(empty);
        await db.SaveChangesAsync();
        var service = Service(db);

        var (deleted, error) = await service.DeleteAsync(s.Agency.Id);
        Assert.False(deleted);
        Assert.Contains("pasife", error);
        Assert.True(await db.Agencies.AnyAsync(a => a.Id == s.Agency.Id));
        Assert.Equal(4, await db.Reservations.CountAsync(r => r.AgencyId == s.Agency.Id));

        Assert.True((await service.DeleteAsync(empty.Id)).Success);
        Assert.False(await db.Agencies.AnyAsync(a => a.Id == empty.Id));
    }

    [Fact]
    public async Task NewAgencyIsCreatedWithFirstUserInOneStep()
    {
        await using var db = Db();
        await SeedAsync(db);
        var service = Service(db);
        const string password = "Synthetic1Password";

        var (ok, error, id) = await service.CreateAsync(new AgencyCreateDto { Name = "  New agency  ", IsActive = true },
            new AgencyUserCreateDto { Name = "First agent", Phone = "0000 000 201", Password = password });
        Assert.True(ok, error);
        var created = await db.Agencies.Include(a => a.Users).SingleAsync(a => a.Id == id);
        Assert.Equal("New agency", created.Name);
        var user = Assert.Single(created.Users);
        Assert.Equal(("First agent", true), (user.Name, user.IsActive));
        Assert.False(string.IsNullOrEmpty(user.PasswordHash));

        // Aynı telefon (biçim farkı olsa da) ya da zayıf şifre: hiçbir şey yazılmaz.
        var count = await db.Agencies.CountAsync();
        var (dup, dupError, _) = await service.CreateAsync(new AgencyCreateDto { Name = "Duplicate" },
            new AgencyUserCreateDto { Name = "Agent", Phone = "0000000201", Password = password });
        Assert.False(dup);
        Assert.Equal("Bu telefon numarası zaten kayıtlı.", dupError);
        Assert.False((await service.CreateAsync(new AgencyCreateDto { Name = "Weak" },
            new AgencyUserCreateDto { Name = "Agent", Phone = "0000000202", Password = "short" })).Success);
        Assert.Equal(count, await db.Agencies.CountAsync());

        // Kullanıcısız oluşturma (eski form) yine çalışır.
        Assert.True((await service.CreateAsync(new AgencyCreateDto { Name = "No user" }, null)).Success);
    }

    [Fact]
    public void PermissionMatrixPageForReservationsEditManagementForAdminOnly()
    {
        var type = typeof(AgencyController);
        Assert.Equal("Admin,Manager", type.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
        Assert.NotNull(type.GetCustomAttribute<RequireModuleAttribute>());
        Assert.NotNull(type.GetCustomAttribute<RequirePermissionAttribute>());

        var posts = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<HttpPostAttribute>() != null).ToList();
        Assert.NotEmpty(posts);
        foreach (var post in posts)
        {
            Assert.NotNull(post.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
            var adminOnly = post.GetCustomAttribute<AuthorizeAttribute>()?.Roles == "Admin";
            // Onay bölümü reservations.edit ile (Manager dahil) kullanılır; geri kalan her yazma yalnız Admin'dedir.
            Assert.Equal(post.Name is not ("Approve" or "Reject"), adminOnly);
        }

        // Manager çekmecede fiyat ve kullanıcı sekmesini görmez; adresle istenirse Bilgiler açılır.
        Assert.Equal("bilgi", AgencyPageModel.NormalizeTab("fiyat", canManage: false));
        Assert.Equal("bilgi", AgencyPageModel.NormalizeTab("kullanici", canManage: false));
        Assert.Equal("ekstre", AgencyPageModel.NormalizeTab("ekstre", canManage: false));
        Assert.Equal("fiyat", AgencyPageModel.NormalizeTab("fiyat", canManage: true));
        Assert.Equal("bilgi", AgencyPageModel.NormalizeTab("<x>", canManage: true));
        Assert.False(AgencyPageModel.TabVisible("fiyat", false));
        Assert.True(AgencyPageModel.TabVisible("rezervasyon", false));

        Assert.Equal("/Admin/Agency?id=12&tab=fiyat", AgencyPageModel.Url(12, "fiyat"));
        Assert.Equal("/Admin/Agency?id=12", AgencyPageModel.Url(12, "bilgi"));
        Assert.Equal("/Admin/Agency?new=1", AgencyPageModel.Url(isNew: true));
        Assert.Equal("/Admin/Agency?id=3&tab=ekstre&from=2026-11-01&to=2026-11-30",
            AgencyPageModel.Url(3, "ekstre", from: new DateTime(2026, 11, 1), to: new DateTime(2026, 11, 30)));
    }

    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}

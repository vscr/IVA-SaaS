using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage T3c-2 — Bugün ekranında önizleme + Onayla. Korunan kurallar:
//   • Önizleme gösterilen alanların sürümünü verir; onay yalnız aynı sürümle ve oda kilidi altında yapılır.
//   • Önizlemeden sonra değişen (tutar, oda, durum) kayıt onaylanmaz; eski bilgiyle hiçbir şey yazılmaz.
//   • Web grubu (GRP-…) bekleyen bütün odalarıyla tek seferde onaylanır; bildirim bir kez gider.
//   • Başka otelin rezervasyonu önizlenemez ve onaylanamaz.
public sealed class DashboardApprovalT3cTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Approval_uses_the_preview_version_confirms_whole_groups_and_stays_in_the_tenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = DateTime.Today.AddDays(10);
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "appr-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "appr-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int single, changedLater, groupA, groupB, groupCancelled;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var rooms = new[] { Room("101"), Room("102"), Room("103"), Room("104") };
                hotelA.Rooms.AddRange(rooms);
                await hotelA.SaveChangesAsync();
                var singleRes = Pending(rooms[0].Id, d, "Tek");
                var changedRes = Pending(rooms[1].Id, d, "Değişecek");
                var g1 = Pending(rooms[2].Id, d.AddDays(5), "Grup", "GRP-APPR");
                var g2 = Pending(rooms[3].Id, d.AddDays(5), "Grup", "GRP-APPR");
                var g3 = Pending(rooms[0].Id, d.AddDays(5), "Grup", "GRP-APPR");
                g3.Status = ReservationStatus.Cancelled;
                hotelA.Reservations.AddRange(singleRes, changedRes, g1, g2, g3);
                await hotelA.SaveChangesAsync();
                (single, changedLater, groupA, groupB, groupCancelled) = (singleRes.Id, changedRes.Id, g1.Id, g2.Id, g3.Id);
            }

            var notified = new List<string>();
            await using (var readA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var approvals = Service(readA, a, notified);

                // Tekli: önizleme sürümüyle onaylanır; ikinci deneme (artık bekleyen yok) değişti sayılır.
                var preview = await approvals.PreviewAsync(single);
                Assert.NotNull(preview);
                Assert.False(preview!.IsGroup);
                Assert.Equal("Tek", Assert.Single(preview.Rooms).GuestName);
                Assert.Equal((true, (string?)null), await approvals.ApproveAsync(single, preview.Version));
                Assert.False((await approvals.ApproveAsync(single, preview.Version)).Success);

                // Önizlemeden sonra tutarı değişen kayıt eski sürümle onaylanmaz.
                var stale = await approvals.PreviewAsync(changedLater);
                await using (var other = new ApplicationDbContext(options, new TestTenant(a)))
                {
                    var row = await other.Reservations.SingleAsync(r => r.Id == changedLater);
                    row.TotalPrice += 500;
                    await other.SaveChangesAsync();
                }
                var (ok, error) = await approvals.ApproveAsync(changedLater, stale!.Version);
                Assert.False(ok);
                Assert.StartsWith("Rezervasyon bilgileri değişti", error);
                Assert.False((await approvals.ApproveAsync(changedLater, "")).Success);

                // Grup: üyelerden birinden açılan önizleme bütün odaları gösterir; onay bekleyen iki oda birlikte onaylanır.
                var group = await approvals.PreviewAsync(groupB);
                Assert.True(group!.IsGroup);
                Assert.Equal(new[] { groupA, groupB, groupCancelled }, group.Rooms.Select(r => r.ReservationId));
                Assert.True((await approvals.ApproveAsync(groupB, group.Version)).Success);
            }

            await using (var check = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var statuses = await check.Reservations.AsNoTracking().OrderBy(r => r.Id).ToDictionaryAsync(r => r.Id, r => r.Status);
                Assert.Equal(ReservationStatus.Confirmed, statuses[single]);
                Assert.Equal(ReservationStatus.Pending, statuses[changedLater]);
                Assert.Equal((ReservationStatus.Confirmed, ReservationStatus.Confirmed, ReservationStatus.Cancelled),
                    (statuses[groupA], statuses[groupB], statuses[groupCancelled]));
            }
            // Tekli için durum bildirimi, grup için tek grup bildirimi (iptal edilen oda hariç).
            Assert.Equal(new[] { $"status:{single}", $"group:{groupA},{groupB}" }, notified);

            // B oteli A'nın kaydını göremez ve onaylayamaz.
            await using (var readB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var approvalsB = Service(readB, b, notified);
                Assert.Null(await approvalsB.PreviewAsync(changedLater));
                Assert.Equal((false, "Rezervasyon bulunamadı."), await approvalsB.ApproveAsync(changedLater, "x"));
            }
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static Room Room(string code) =>
        new() { Name = "Oda " + code, RoomCode = code, Capacity = 4, BasePrice = 1000, IsActive = true };

    private static Reservation Pending(int roomId, DateTime checkIn, string name, string? externalId = null) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), GuestName = name, GuestCount = 2,
        Status = ReservationStatus.Pending, Currency = "TL", TotalPrice = 2000, PaymentMethod = PaymentMethods.BankTransfer,
        ExternalId = externalId
    };

    private static DashboardApprovalService Service(ApplicationDbContext db, Guid tenant, List<string> notified)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new TestTenant(tenant));
        var reservations = new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db);
        var notifications = Notifications.For(notified);
        return new DashboardApprovalService(db, reservations, new TenantAvailabilityCache(cache), notifications,
            NullLogger<DashboardApprovalService>.Instance);
    }

    // Yalnız durum ve grup bildirimleri beklenir; argümanları kaydeder, başka bildirim testi düşürür.
    public class Notifications : System.Reflection.DispatchProxy
    {
        private List<string> _log = null!;
        public static IReservationNotificationService For(List<string> log)
        {
            var proxy = Create<IReservationNotificationService, Notifications>();
            ((Notifications)(object)proxy)._log = log;
            return proxy;
        }
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            _log.Add(method!.Name switch
            {
                nameof(IReservationNotificationService.NotifyStatusChangedAsync) => $"status:{args![0]}",
                nameof(IReservationNotificationService.NotifyGroupReservationAsync) =>
                    "group:" + string.Join(",", ((List<int>)args![0]!).Order()) + (Equals(args[2], true) ? "" : ":new"),
                _ => throw new InvalidOperationException("Beklenmeyen bildirim: " + method.Name)
            });
            return Task.CompletedTask;
        }
    }

    private sealed class KeyTranslator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "tr";
        public string FlagIcon => "";
        public string Url(string path) => path;
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}

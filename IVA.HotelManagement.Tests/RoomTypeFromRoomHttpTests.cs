using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 2. aşama, "Bu oda için oda tipi oluştur" gerçek HTTP hattında (PostgreSQL, kısıtlı rol):
// tipsiz odanın düzenleme sayfasında düğme ana formun dışındaki ayrı POST formunu gönderir; antiforgery zorunlu; başarıda
// düzenleme sayfasına döner (PRG), oda tipe bağlanır ve düğme kaybolur; başka otelin odası 404 ve hiçbir şey yazılmaz.
// Channex kaynaklı otelde eşlemenin değişmediği notu görünür, diğer otelde görünmez.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UntypedRoomCreatesItsTypeFromTheEditPage()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "type-from-room-a");
        var b = await HotelAsync(host, "type-from-room-b");
        var edit = $"/Admin/RoomManagement/Edit/{a.Room}";
        var action = $"/Admin/RoomManagement/CreateTypeFromRoom/{a.Room}";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = await db.Rooms.SingleAsync(r => r.Id == a.Room);
            room.ExtraGuestPrice = 250; room.Capacity = 3; room.BreakfastPricePerPersonPerNight = 120;
            await db.SaveChangesAsync();
        }

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, edit));
        Assert.Contains("<form id=\"createTypeFromRoom\" method=\"post\" action=\"" + action + "\">", html);
        Assert.Contains("form=\"createTypeFromRoom\"", html);
        Assert.Contains("Bu oda için oda tipi oluştur", html);
        Assert.DoesNotContain("data-room-type-channel-note", html);

        using (var noCsrf = await owner.PostAsync(action, new FormUrlEncodedContent(new Dictionary<string, string>())))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var foreign = await IsolatedSaasHost.PostAsync(owner, edit, $"/Admin/RoomManagement/CreateTypeFromRoom/{b.Room}", new()))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using (var created = await IsolatedSaasHost.PostAsync(owner, edit, action, new()))
        {
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            Assert.Equal(edit, created.Headers.Location?.OriginalString);
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = await db.Rooms.AsNoTracking().Include(r => r.RoomType).SingleAsync(r => r.Id == a.Room);
            Assert.NotNull(room.RoomType);
            Assert.Equal(("Synthetic type-from-room-a", 1000m, 3, 2, 250m),
                (room.RoomType!.Name, room.RoomType.BasePrice, room.RoomType.Capacity, room.RoomType.BaseGuestCount, room.RoomType.ExtraGuestPrice));
            Assert.Equal((1000m, 120m), (room.BasePrice, room.BreakfastPricePerPersonPerNight));
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Empty(await db.RoomTypes.ToListAsync());
            Assert.Null((await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == b.Room)).RoomTypeId);
        }

        html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, edit));
        Assert.Contains("Oda tipi oluşturuldu ve bu oda tipe bağlandı.", html);
        Assert.DoesNotContain("createTypeFromRoom", html);
        using (var again = await IsolatedSaasHost.PostAsync(owner, edit, action, new()))
            Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Contains("Bu odanın zaten bir oda tipi var.", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, edit)));

        // Channex kaynaklı otel: düğme kalır, eşlemenin değişmediği notu görünür.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            // Modül hakkı yalnız Channex etkinleştirme akışında verilir; test kaydı doğrudan yazar (Channex'e bağlanılmaz).
            var tenant = await db.Tenants.SingleAsync(t => t.Id == b.Id);
            tenant.AllowedModulesJson = System.Text.Json.JsonSerializer.Serialize(
                ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Append(ModuleKeys.ChannelChannex).Distinct().Order());
            tenant.ChannexWebhookEnabled = true;
            await db.SaveChangesAsync();
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(b.Id);
            var tenant = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.AsNoTracking().SingleAsync(t => t.Id == b.Id);
            Assert.True(tenant.ChannexWebhookEnabled);
            Assert.Contains(ModuleKeys.ChannelChannex, tenant.AllowedModulesJson);
        }
        using var other = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(other, b.Email);
        html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(other, $"/Admin/RoomManagement/Edit/{b.Room}"));
        Assert.Contains("form=\"createTypeFromRoom\"", html);
        Assert.Contains("data-room-type-channel-note", html);
        // 23.11.2026: otel sahibine "Channex" adı gösterilmez; not aynı uyarıyı sade dille verir.
        Assert.Contains("Rezervasyon sitelerindeki eşleşme değişmez: oda sitelerde bugünkü oda tipiyle satılmaya devam eder.", html);
        Assert.DoesNotContain("Channex oda tipi", html);
    }
}

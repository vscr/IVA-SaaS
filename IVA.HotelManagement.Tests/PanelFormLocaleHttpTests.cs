using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task BulkPriceFormUsesExactDecimalsAndRejectsMalformedOrForeignRowsBeforeAnyWrite()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "bulk-locale-a"); var b = await HotelAsync(host, "bulk-locale-b");
        using var client = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(client, a.Email);
        // 23.11.2026: form Fiyatlar sayfasında; kayıt ucu aynı (POST /Admin/RoomManagement/Pricing).
        const string path = "/Admin/RoomManagement/Pricing", page = "/Admin/Prices";
        var next = Day;
        Dictionary<string, string> Form(string amount) => new()
        {
            ["rows[0].RoomIds[0]"] = a.Room.ToString(), ["rows[0].Action"] = "SetPrice",
            ["rows[0].StartDate"] = next.ToString("yyyy-MM-dd"), ["rows[0].EndDate"] = next.AddDays(1).ToString("yyyy-MM-dd"),
            ["rows[0].Price"] = amount, ["rows[0].SeasonName"] = "İğdır Şule Çınar", ["replaceSeasons"] = "false"
        };
        foreach (var role in new[] { TenantRole.Owner, TenantRole.Administrator })
        {
            if (role != TenantRole.Owner) await MembershipAndLoginAsync(host, a, client, role);
            foreach (var amount in new[] { "1000.25", "1000,25" })
            {
                using var saved = await IsolatedSaasHost.PostAsync(client, page, path, Form(amount));
                Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                Assert.Equal(1000.25m, (await db.RoomPricings.SingleAsync(p => p.StartDate == next)).Price);
                Assert.Empty(await db.RoomPricings.IgnoreQueryFilters().Where(p => p.TenantId == b.Id).ToListAsync());
                next = next.AddDays(3);
            }
            // Kayıtlı sezon listesi kuruşu yuvarlamaz (Channex test 4: 312,66 → "313" görünüyordu).
            var listed = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, page));
            Assert.Contains("1.000,25 ₺", listed); Assert.DoesNotContain(">1.000 ₺<", listed);
            var before = await FormLocaleDigest(host);
            foreach (var change in new[] { "1,000.25", "1.000,25", "1e3", "invalid", "9999999999999999999999999999999999", "date", "reverse", "enum", "foreign" })
            {
                var bad = Form("1000.25");
                if (change == "date") bad["rows[0].StartDate"] = "invalid-date";
                else if (change == "reverse") bad["rows[0].EndDate"] = next.AddDays(-1).ToString("yyyy-MM-dd");
                else if (change == "enum") bad["rows[0].Action"] = "invalid-action";
                else if (change == "foreign") bad["rows[0].RoomIds[0]"] = b.Room.ToString();
                else bad["rows[0].Price"] = change;
                using var denied = await IsolatedSaasHost.PostAsync(client, page, path, bad);
                Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
                var html = WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync());
                Assert.Contains("Kaydedilmedi", html); Assert.DoesNotContain("The value", html);
                Assert.Equal(before, await FormLocaleDigest(host));
            }
            var partial = Form("1000.25");
            foreach (var pair in Form("1,000.25"))
                if (pair.Key.StartsWith("rows[0].", StringComparison.Ordinal)) partial[pair.Key.Replace("rows[0].", "rows[1].")] = pair.Value;
            using (var rejected = await IsolatedSaasHost.PostAsync(client, page, path, partial))
            { Assert.Equal(HttpStatusCode.OK, rejected.StatusCode); Assert.Equal(before, await FormLocaleDigest(host)); }
            var duplicate = Form("1000.25").ToList();
            duplicate.Add(new("rows[0].Price", "2000.50"));
            duplicate.Add(new("__RequestVerificationToken", IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, page), "__RequestVerificationToken")));
            using var repeated = await client.PostAsync(path, new FormUrlEncodedContent(duplicate));
            Assert.Equal(HttpStatusCode.OK, repeated.StatusCode); Assert.Equal(before, await FormLocaleDigest(host));
        }
        var held = Form("1000.25"); held["__RequestVerificationToken"] = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, page), "__RequestVerificationToken");
        var final = await FormLocaleDigest(host);
        await MembershipAndLoginAsync(host, a, client, TenantRole.Staff);
        using (var denied = await client.GetAsync(path)) AssertAccessDenied(denied);
        using (var denied = await client.PostAsync(path, new FormUrlEncodedContent(held))) AssertAccessDenied(denied);
        Assert.Equal(final, await FormLocaleDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnifiedRoomDecimalFormsKeepDotCommaAndRejectAmbiguousAmountsWithoutOverwrite()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "room-locale"); var catalog = await RoomFormCatalog(host, hotel);
        using var client = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(client, hotel.Email);
        var path = $"/Admin/RoomManagement/Edit/{hotel.Room}";
        foreach (var role in new[] { TenantRole.Owner, TenantRole.Administrator })
        {
            if (role != TenantRole.Owner) await MembershipAndLoginAsync(host, hotel, client, role);
            foreach (var separator in new[] { ".", "," })
            {
                var form = RoomHttpForm(hotel.Room, IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, path), "Options.Version"), catalog);
                foreach (var name in new[] { "BasePrice", "ExtraGuestPrice", "BreakfastPricePerPersonPerNight", "Options.Extras[0].Price" })
                    form[name] = form[name].Replace(".", separator);
                using var saved = await IsolatedSaasHost.PostAsync(client, path, path, form);
                Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var room = await db.Rooms.SingleAsync();
                // 23.11.2026: oda düzenlemede fiyat formdan okunmaz (Fiyatlar sayfasında değişir); ek hizmet tutarı noktalı/virgüllü kaydedilir.
                Assert.Equal((1000m, 0m, 0m), (room.BasePrice, room.ExtraGuestPrice, room.BreakfastPricePerPersonPerNight));
                Assert.Equal(12.35m, (await db.RoomExtraServices.SingleAsync()).Price);
            }
            var before = await FormLocaleDigest(host);
            foreach (var amount in new[] { "1,000.25", "1.000,25", "1e3", "invalid" })
            {
                var form = RoomHttpForm(hotel.Room, IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, path), "Options.Version"), catalog);
                form["BasePrice"] = amount;
                using var denied = await IsolatedSaasHost.PostAsync(client, path, path, form);
                Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
                Assert.Contains("Geçerli bir sayı girin", WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
                Assert.Equal(before, await FormLocaleDigest(host));
            }
        }
    }

    private static async Task<string> FormLocaleDigest(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var prices = await db.RoomPricings.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id).ToListAsync();
        var rooms = await db.Rooms.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.TenantId, p.Name, p.BasePrice, p.ExtraGuestPrice, p.BreakfastPricePerPersonPerNight, p.UpdatedAt }).ToListAsync();
        var extras = await db.RoomExtraServices.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.TenantId, p.RoomId, p.Price }).ToListAsync();
        return JsonSerializer.Serialize(new { prices = prices.Select(p => new { p.Id, p.TenantId, p.RoomId, p.StartDate, p.EndDate, p.Price, p.SeasonName, p.UpdatedAt }), rooms, extras });
    }
}

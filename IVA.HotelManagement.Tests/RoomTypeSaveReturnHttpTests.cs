using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026: Oda tipi kaydedilemezse hata sayfası /Admin/RoomType/Save adresinde açılıyordu (sayfa üstte, F5 formu yeniden
// gönderiyordu). Artık Post/Redirect/Get: formun kendi GET adresine #rty-errors ile dönülür, yazılan değerler ve hata bir
// kez gelir; sonraki düz ziyaret temizdir.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomTypeSaveErrorReturnsToTheFormGetAddressWithTypedValuesOnce()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "rty-return-a");
        int typeId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var type = new RoomType { Name = "Mevcut Tip", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            db.Add(type); await db.SaveChangesAsync(); typeId = type.Id;
        }
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);

        // New type: a price that cannot bind comes back as typed, together with the name.
        var create = new Dictionary<string, string>
        {
            ["Id"] = "0", ["Name"] = "Taslak Bungalov", ["SortOrder"] = "0", ["Capacity"] = "2", ["BaseGuestCount"] = "2",
            ["MaxChildren"] = "0", ["BasePrice"] = "abc", ["ExtraGuestPrice"] = "0"
        };
        using (var refused = await IsolatedSaasHost.PostAsync(owner, "/Admin/RoomType/Create", "/Admin/RoomType/Save", create))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal("/Admin/RoomType/Create#rty-errors", refused.Headers.Location?.OriginalString);
        }
        var kept = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/RoomType/Create"));
        Assert.Contains("id=\"rty-errors\"", kept);
        Assert.Contains("validation-summary-errors", kept);
        Assert.Contains("value=\"Taslak Bungalov\"", kept);
        Assert.Contains("value=\"abc\"", kept);
        var clean = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/RoomType/Create"));
        Assert.DoesNotContain("Taslak Bungalov", clean);
        Assert.Contains("validation-summary-valid", clean);

        // Existing type: the refusal returns to its own edit address; the draft does not leak into another type's form.
        // 23.11.2026: kayıtlı tipin formunda fiyat alanı yok (Fiyatlar sayfası); bağlanamayan değer bir tip alanında (kapasite).
        var edit = new Dictionary<string, string>
        {
            ["Id"] = typeId.ToString(), ["Name"] = "Yeni Ad", ["SortOrder"] = "0", ["Capacity"] = "abc", ["MaxChildren"] = "0"
        };
        using (var refused = await IsolatedSaasHost.PostAsync(owner, $"/Admin/RoomType/Edit/{typeId}", "/Admin/RoomType/Save", edit))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal($"/Admin/RoomType/Edit/{typeId}#rty-errors", refused.Headers.Location?.OriginalString);
        }
        Assert.DoesNotContain("Yeni Ad", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/RoomType/Create")));
        using (var refused = await IsolatedSaasHost.PostAsync(owner, $"/Admin/RoomType/Edit/{typeId}", "/Admin/RoomType/Save", edit))
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        var editKept = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/RoomType/Edit/{typeId}"));
        Assert.Contains("value=\"Yeni Ad\"", editKept);
        Assert.Contains("validation-summary-errors", editKept);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal("Mevcut Tip", (await db.RoomTypes.SingleAsync(t => t.Id == typeId)).Name);
            Assert.False(await db.RoomTypes.AnyAsync(t => t.Name == "Taslak Bungalov"));
        }
    }
}

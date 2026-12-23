using System.Net;
using System.Text;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IVA.HotelManagement.Tests;
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelListsWordsHttpReadOnlyMenusAndForeignWritesKeepTenantBoundaries()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);
        var a=await HotelAsync(host,"lists-a");var b=await HotelAsync(host,"lists-b");
        int typeId, extraId, pageId;
        await using(var scope=host.Services.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var type=new RoomType{Name="Foreign room type",Capacity=2,BaseGuestCount=2};
            var extra=new ExtraService{Name="Foreign extra"};
            var page=new Page{Title="Foreign page",Slug="foreign-page"};
            db.AddRange(type,extra,page);await db.SaveChangesAsync();typeId=type.Id;extraId=extra.Id;pageId=page.Id;
        }
        using var owner=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(owner,a.Email);
        foreach(var pair in new[]{("/Admin/RoomType","/Admin/RoomType/Delete/"+typeId),("/Admin/ExtraService","/Admin/ExtraService/Delete/"+extraId),("/Admin/PageManagement","/Admin/PageManagement/Delete/"+pageId)}) {
            using var response=await IsolatedSaasHost.PostAsync(owner,pair.Item1,pair.Item2,new());
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Redirect);
        }
        await MembershipAsync(host,a,TenantRole.Staff,true);
        using var reader=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(reader,a.Email);
        reader.DefaultRequestHeaders.Add("X-Requested-With","XMLHttpRequest");
        foreach(var pair in new[]{("/Admin/RoomType","/Admin/RoomType/Delete/"+typeId),("/Admin/ExtraService","/Admin/ExtraService/Delete/"+extraId),("/Admin/PageManagement","/Admin/PageManagement/Delete/"+pageId)}){
            using var denied=await reader.GetAsync(pair.Item1);
            Assert.True(denied.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
            Assert.DoesNotContain("data-list-actions",await denied.Content.ReadAsStringAsync());
            using var response=await IsolatedSaasHost.PostAsync(reader,"/Admin/Calendar",pair.Item2,new());
            Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        }
        await using(var scope=host.Services.CreateAsyncScope()){
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.True(await db.RoomTypes.AnyAsync(t=>t.Id==typeId));Assert.True(await db.ExtraServices.AnyAsync(e=>e.Id==extraId));Assert.True(await db.Pages.AnyAsync(p=>p.Id==pageId));
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelListsWordsHttpSupportEmailAndExchangeDisclosureFollowTheirContracts()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);
        var hotel=await HotelAsync(host,"lists-support");
        await using(var scope=host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id,"Synthetic payment",[ModuleKeys.OnlinePayment,ModuleKeys.ExtraServices]);
        using var client=host.Client(hotel.Host);await IsolatedSaasHost.LoginAsync(client,hotel.Email);
        var contact=await IsolatedSaasHost.PageAsync(client,"/Admin/Contact");
        Assert.Contains("placeholder=\"https://www.google.com/maps/embed?pb=...\"",contact);
        foreach (var invalidMap in new[] { "<iframe width=\"600\"></iframe>", "<div>invalid</div>", "https://example.test/maps" })
        {
            using var rejected = await IsolatedSaasHost.PostAsync(client, "/Admin/Contact", "/Admin/SiteSettings/UpdateContact",
                new() { ["mapUrl"] = invalidMap, ["returnTab"] = "iletisim" });
            Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
            var errorPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, "/Admin/Contact"));
            Assert.Contains("yerleştirme", errorPage);
            Assert.DoesNotContain("iframe kodu", errorPage);
            Assert.DoesNotContain("(src)", errorPage);
            Assert.DoesNotContain("(embed)", errorPage);
        }
        var configuration=host.Services.GetRequiredService<IConfiguration>();
        configuration["Platform:SupportEmail"]="";
        var without=await IsolatedSaasHost.PageAsync(client,"/Admin/PaymentMethods");
        Assert.DoesNotContain("POS bilgilerinizi değiştirmek için bize yazın",WebUtility.HtmlDecode(without));
        configuration["Platform:SupportEmail"]="support@example.test";
        var with=await IsolatedSaasHost.PageAsync(client,"/Admin/PaymentMethods");
        Assert.Contains("mailto:support@example.test",with);
        Assert.Contains("POS bilgilerinizi değiştirmek için bize yazın",WebUtility.HtmlDecode(with));
        using var platform=host.Client(IsolatedSaasHost.PlatformHost);await IsolatedSaasHost.LoginAsync(platform,IsolatedSaasHost.PlatformEmail);
        using(var save=await IsolatedSaasHost.PostAsync(platform,"/Platform/"+hotel.Id,"/Platform/"+hotel.Id+"/ExchangeRate",
            new(){["apiKey"]="0123456789abcdef0123abcd"})) Assert.Equal(HttpStatusCode.Redirect,save.StatusCode);
        var detail=await IsolatedSaasHost.PageAsync(platform,"/Platform/"+hotel.Id);
        Assert.Contains("id=\"platform-exchange-advanced\"",detail);
        Assert.Contains("keep-place.js",detail);
    }
}

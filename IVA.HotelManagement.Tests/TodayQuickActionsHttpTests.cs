using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static async Task<(Hotel Hotel, int Arrival, int Departure, int Overdue)> TodayHotelAsync(IsolatedSaasHost host, string slug)
    {
        var hotel = await HotelAsync(host, slug);
        var today = TenantTimeZone.NowIn("Europe/Istanbul").Date;
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rooms = new[] {
            new Room { Name="Oda 102", RoomCode="102", IsActive=true, Capacity=2, BaseGuestCount=2, BasePrice=1000 },
            new Room { Name="Oda 201", RoomCode="201", IsActive=true, Capacity=2, BaseGuestCount=2, BasePrice=1000 }
        };
        db.Rooms.AddRange(rooms); await db.SaveChangesAsync();
        Reservation Stay(int room, DateTime from, DateTime to, ReservationStatus status, string name) => new() {
            RoomId=room, CheckInDate=from, CheckOutDate=to, Status=status, GuestName=name, GuestPhone="0532 123 45 67",
            GuestCount=2, TotalPrice=1000, PaidAmount=0, Currency="TL", PaymentMethod=PaymentMethods.Cash, Source=ReservationSources.Direct
        };
        var arrival=Stay(hotel.Room,today,today.AddDays(2),ReservationStatus.Confirmed,"Gelen Misafir");
        var departure=Stay(rooms[0].Id,today.AddDays(-2),today,ReservationStatus.CheckedIn,"Çıkan Misafir");
        var overdue=Stay(rooms[1].Id,today.AddDays(-5),today.AddDays(-3),ReservationStatus.CheckedIn,"Gecikmiş Misafir");
        db.Reservations.AddRange(arrival,departure,overdue); await db.SaveChangesAsync();
        // Reproduce an older booking, not one pulled into the query by CreatedAt today.
        await db.Reservations.Where(r=>r.Id==overdue.Id).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.CreatedAt,DateTime.UtcNow.AddDays(-7)));
        return (hotel,arrival.Id,departure.Id,overdue.Id);
    }

    private static async Task<JsonElement> TodayPost(HttpClient client,string path,Dictionary<string,string> fields)
    {
        var page=await IsolatedSaasHost.PageAsync(client,"/Admin/Dashboard");
        fields["__RequestVerificationToken"]=IsolatedSaasHost.Input(page,"__RequestVerificationToken");
        using var request=new HttpRequestMessage(HttpMethod.Post,path){Content=new FormUrlEncodedContent(fields)};
        request.Headers.Add("X-Requested-With","XMLHttpRequest");
        using var response=await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TodayQuickActionsPartialFullPaymentVersionReplayAndUpdatedLists()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);
        var a=await TodayHotelAsync(host,"today-pay");
        using var owner=host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);
        async Task<Dictionary<string,string>> Form(string amount) {
            var html=await IsolatedSaasHost.PageAsync(owner,$"/Admin/ReservationManagement/TodayActions/{a.Arrival}");
            return new() { ["reservationId"]=a.Arrival.ToString(), ["amountText"]=amount, ["method"]=PaymentMethods.Cash,
                ["date"]=DateTime.Today.ToString("yyyy-MM-dd"), ["note"]="Sentetik tahsilat", ["version"]=IsolatedSaasHost.Input(html,"version") };
        }
        var form=await Form("250,50");
        // Both concurrent and later replay of the same partial-payment form are rejected.
        var pair=await Task.WhenAll(TodayPost(owner,"/Admin/ReservationManagement/TodayCollect",new(form)),
            TodayPost(owner,"/Admin/ReservationManagement/TodayCollect",new(form)));
        Assert.Single(pair.Where(j=>j.GetProperty("success").GetBoolean()));
        Assert.False((await TodayPost(owner,"/Admin/ReservationManagement/TodayCollect",new(form))).GetProperty("success").GetBoolean());
        await using(var scope=host.Services.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(250.50m,(await db.Reservations.AsNoTracking().SingleAsync(r=>r.Id==a.Arrival)).PaidAmount);
            Assert.Single(await db.PaymentEntries.Where(e=>e.ReservationId==a.Arrival).ToListAsync());
            var dash=await scope.ServiceProvider.GetRequiredService<IDashboardService>().GetDashboardDataAsync();
            Assert.Equal(749.50m,dash.Arrivals.Single(r=>r.Id==a.Arrival).Balance);
            Assert.Equal(749.50m,dash.InHouse.Single(r=>r.Id==a.Arrival).Balance);
            Assert.Equal(749.50m,dash.RecentList.Single(r=>r.Id==a.Arrival).Balance);
            Assert.Equal(250.50m,dash.CashNet);
        }
        Assert.False((await TodayPost(owner,"/Admin/ReservationManagement/TodayCollect",await Form("750,00"))).GetProperty("success").GetBoolean());
        Assert.True((await TodayPost(owner,"/Admin/ReservationManagement/TodayCollect",await Form("749,50"))).GetProperty("success").GetBoolean());
        var paid=await IsolatedSaasHost.PageAsync(owner,$"/Admin/ReservationManagement/TodayActions/{a.Arrival}");
        Assert.DoesNotContain("TodayCollect\"",paid);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TodayQuickActionsOverdueCheckInOutKbsAndLocalReturn()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);
        var a=await TodayHotelAsync(host,"today-status");
        using var owner=host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);
        var page=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,"/Admin/Dashboard?tab=today&f=overdue"));
        Assert.Contains("Çıkışı kontrol et",page);
        Assert.Contains($"id=\"res-{a.Overdue}\"",page);
        Assert.Contains($"f=overdue#res-{a.Overdue}",page);
        // B3: tek sütun; tutarlar gizlenmez, Kasa → Oda durumu → Son rezervasyonlar listeden sonra gelir.
        Assert.DoesNotContain("finToggle",page); Assert.DoesNotContain("fin-mask",page); Assert.DoesNotContain("today-aside",page);
        var order=new[]{"id=\"dashDaily\"","id=\"todayFinance\"","id=\"todayRooms\"","id=\"dashRecent\""}.Select(id=>page.IndexOf(id,StringComparison.Ordinal)).ToArray();
        Assert.All(order,i=>Assert.True(i>0)); Assert.Equal(order.OrderBy(i=>i),order);
        Assert.Contains(">Kasa</h2>",page); Assert.Contains("Oda durumu",page); Assert.Contains("1 çıkışı gecikti",page);
        var back=$"/Admin/Dashboard?tab=today&f=arrivals#res-{a.Arrival}";
        foreach(var returned in new[]{back,"https://outside.example/bad","//outside.example/bad","/\\outside.example/bad"}) {
            var detail=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
                $"/Admin/ReservationManagement/Detail/{a.Arrival}?returnUrl={Uri.EscapeDataString(returned)}"));
            Assert.Contains($"href=\"{(returned==back?back:"/Admin/ReservationManagement")}\"",detail);
            if(returned!=back) Assert.DoesNotContain("outside.example",detail);
        }
        var actions=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
            $"/Admin/ReservationManagement/TodayActions/{a.Overdue}?returnUrl={Uri.EscapeDataString(back)}"));
        Assert.DoesNotContain("KbsDaily#res-",actions);
        var arrivingActions=await IsolatedSaasHost.PageAsync(owner,$"/Admin/ReservationManagement/TodayActions/{a.Arrival}");
        Assert.Contains($"/Admin/ReservationManagement/KbsDaily#res-{a.Arrival}",arrivingActions);
        var kbs=await IsolatedSaasHost.PageAsync(owner,"/Admin/ReservationManagement/KbsDaily");
        Assert.Contains($"id=\"res-{a.Arrival}\"",kbs);
        Assert.Contains("Kimlik henüz girilmedi",actions);
        Assert.Contains("Çıkış yap",actions);
        Assert.Contains("href=\"tel:+905321234567\"",actions);
        Assert.Contains("href=\"https://wa.me/905321234567\"",actions);
        Assert.True((await TodayPost(owner,"/Admin/ReservationManagement/TodayStatus",new(){["id"]=a.Arrival.ToString(),["newStatus"]="2"})).GetProperty("success").GetBoolean());
        Assert.True((await TodayPost(owner,"/Admin/ReservationManagement/TodayStatus",new(){["id"]=a.Overdue.ToString(),["newStatus"]="3"})).GetProperty("success").GetBoolean());
        Assert.True((await TodayPost(owner,"/Admin/ReservationManagement/TodayStatus",new(){["id"]=a.Departure.ToString(),["newStatus"]="4"})).GetProperty("success").GetBoolean());
        Assert.Equal(ReservationStatus.Cancelled,await StatusAsync(host,a.Hotel,a.Departure));
        Assert.Equal(ReservationStatus.CheckedIn,await StatusAsync(host,a.Hotel,a.Arrival));
        Assert.Equal(ReservationStatus.CheckedOut,await StatusAsync(host,a.Hotel,a.Overdue));
        await using var scope=host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
        var dto=await scope.ServiceProvider.GetRequiredService<IDashboardService>().GetDashboardDataAsync();
        Assert.Empty(dto.OverdueDepartures);
        Assert.Equal(dto.InHouse.Sum(r=>r.GuestCount+r.ChildCount),dto.InHouseGuests);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TodayQuickActionsRolesAndForeignTenantReturn403Or404()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);
        var a=await TodayHotelAsync(host,"today-role-a");var b=await TodayHotelAsync(host,"today-role-b");
        using var client=host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(client,a.Hotel.Email);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync($"/Admin/ReservationManagement/TodayActions/{b.Arrival}")).StatusCode);
        foreach(var path in new[]{"TodayCollect","TodayStatus"}) {
            using var foreign=await IsolatedSaasHost.PostAsync(client,"/Admin/Dashboard","/Admin/ReservationManagement/"+path,
                new(){["reservationId"]=b.Arrival.ToString(),["id"]=b.Arrival.ToString(),["newStatus"]="2",["amountText"]="1",["version"]="1"});
            Assert.Equal(HttpStatusCode.NotFound,foreign.StatusCode);
        }
        await MembershipAndLoginAsync(host,a.Hotel,client,TenantRole.Staff);
        var staffDashboard=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client,"/Admin/Dashboard"));
        Assert.DoesNotContain("today-balance",staffDashboard);
        Assert.DoesNotContain("Kalan ₺",staffDashboard);
        Assert.DoesNotContain("id=\"todayFinance\"",staffDashboard);   // B3: personel Kasa bölümünü görmez
        Assert.Contains("id=\"todayRooms\"",staffDashboard); Assert.Contains("id=\"dashRecent\"",staffDashboard);
        var staff=await IsolatedSaasHost.PageAsync(client,$"/Admin/ReservationManagement/TodayActions/{a.Arrival}");
        Assert.Contains("Giriş yap",WebUtility.HtmlDecode(staff));
        Assert.DoesNotContain("today-amount-strip",staff);
        Assert.DoesNotContain("KbsDaily",staff);
        Assert.DoesNotContain("TodayCollect",staff); Assert.DoesNotContain("todayCancel",staff); Assert.DoesNotContain(">Düzenle<",staff);
        foreach(var path in new[]{"TodayCollect","TodayStatus"}) {
            using var denied=await IsolatedSaasHost.PostAsync(client,"/Admin/Dashboard","/Admin/ReservationManagement/"+path,
                new(){["reservationId"]=a.Arrival.ToString(),["id"]=a.Arrival.ToString(),["newStatus"]="4",["amountText"]="1"});
            Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        }
        await MembershipAndLoginAsync(host,a.Hotel,client,TenantRole.Administrator);
        var administrator=await IsolatedSaasHost.PageAsync(client,$"/Admin/ReservationManagement/TodayActions/{a.Arrival}");
        Assert.Contains("TodayCollect",administrator);
        Assert.Contains("TodayStatus",administrator);
        Assert.Contains("todayCancel",administrator);
    }
}

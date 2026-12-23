using System.Net;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Kurulum sihirbazı 2. adım "her birim ayrı" girişi (Panel-Sadeleştirme #11): birim başına bir oda tipi ve bir oda,
/// yeniden kaydetmede kopya yok, hata sonrası girilenler korunur, oda tipi girişi değişmez — HTTP, yerel PostgreSQL.
/// </summary>
public sealed class SetupWizardUnitsHttpTests
{
    private sealed record Hotel(Guid Id, string Host, string Email);

    private sealed record RoomRow(string Code, string Name, string? TypeName, int Capacity, int BaseGuestCount, int MaxChildren, decimal BasePrice);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug, email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        return new Hotel(result.Tenant.Id, slug + ".localhost", email);
    }

    private static async Task<HttpClient> OwnerAtStep2Async(IsolatedSaasHost host, Hotel hotel, string businessType)
    {
        var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        await SetupWizardDriver.StepAsync(owner, 1, new()
        {
            ["BusinessName"] = "Synthetic Units", ["BusinessType"] = businessType, ["ContactEmail"] = hotel.Email,
            ["ContactAddress"] = "Synthetic Cad. 4, Muğla"
        });
        return owner;
    }

    private static async Task<(List<RoomRow> Rooms, int Types, SetupWizardState State)> ReadAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rooms = await db.Rooms.AsNoTracking().OrderBy(r => r.RoomCode)
            .Select(r => new RoomRow(r.RoomCode, r.Name, r.RoomType!.Name, r.Capacity, r.BaseGuestCount, r.MaxChildren, r.BasePrice))
            .ToListAsync();
        var types = await db.RoomTypes.CountAsync();
        var state = SetupWizardState.Parse(await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync(SetupWizardState.SettingKey));
        return (rooms, types, state);
    }

    private static Dictionary<string, string> Units(params (string Id, string Name, int Adults, int Children, string Price)[] units)
    {
        var form = new Dictionary<string, string> { ["Mode"] = SetupWizardState.UnitsMode };
        for (var i = 0; i < units.Length; i++)
        {
            form[$"Units[{i}].Id"] = units[i].Id;
            form[$"Units[{i}].Name"] = units[i].Name;
            form[$"Units[{i}].Adults"] = units[i].Adults.ToString();
            form[$"Units[{i}].Children"] = units[i].Children.ToString();
            form[$"Units[{i}].Price"] = units[i].Price;
        }
        return form;
    }

    private static bool IsChecked(string html, string id) =>
        System.Text.RegularExpressions.Regex.IsMatch(html, $"<input\\b[^>]*\\bid=\"{id}\"[^>]*\\bchecked\\b");

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnitModeCreatesOneTypeAndOneRoomPerUnitAndRerunsWithoutDuplicates()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "units-bungalow");
        using var owner = await OwnerAtStep2Async(host, hotel, "bungalow");

        // Bungalov işletmesinde "her birim ayrı" seçili açılır; oda tipi bölümü de sayfada durur (eski form alanları).
        var page = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2");
        Assert.True(IsChecked(page, "mode-units"));
        Assert.False(IsChecked(page, "mode-types"));
        Assert.Equal("Bungalov 1", SetupWizardDriver.TryInput(page, "Units[0].Name"));
        Assert.Equal("Bungalov", SetupWizardDriver.TryInput(page, "Types[0].Name"));

        // "4 birim oluştur" kısayolu: listeyi 4'e tamamlar, son birimin kişi sayısını ve fiyatını taşır, kaydetmez.
        using (var fill = await IsolatedSaasHost.PostAsync(owner, "/Setup/Step/2", "/Setup/Step/2", new()
        {
            ["Mode"] = "units", ["Units[0].Id"] = "0", ["Units[0].Name"] = "Bungalov 1", ["Units[0].Adults"] = "3",
            ["Units[0].Children"] = "1", ["Units[0].Price"] = "2500", ["UnitTarget"] = "4", ["nav"] = "fillunits"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, fill.StatusCode);
            var html = await fill.Content.ReadAsStringAsync();
            Assert.Equal(["Bungalov 1", "Bungalov 2", "Bungalov 3", "Bungalov 4"],
                Enumerable.Range(0, 4).Select(i => SetupWizardDriver.TryInput(html, $"Units[{i}].Name")));
            Assert.Null(SetupWizardDriver.TryInput(html, "Units[4].Name"));
            Assert.Equal("3", SetupWizardDriver.TryInput(html, "Units[3].Adults"));
            Assert.Equal("2500", SetupWizardDriver.TryInput(html, "Units[3].Price"));
            Assert.True(IsChecked(html, "mode-units"));
        }
        Assert.Equal(0, (await ReadAsync(host, hotel)).Types);

        await SetupWizardDriver.StepAsync(owner, 2, Units(
            ("0", "Çam Evi", 2, 0, "2500"), ("0", "Bungalov 2", 4, 2, "3200,50"), ("0", "Bungalov 3", 3, 1, "2800")));

        var (rooms, types, state) = await ReadAsync(host, hotel);
        Assert.Equal(3, types);
        Assert.Equal(SetupWizardState.UnitsMode, state.RoomsMode);
        Assert.Equal(3, state.RoomTypeIds.Count);
        Assert.Equal(
            [
                new RoomRow("B1", "Çam Evi", "Çam Evi", 2, 2, 0, 2500m),
                new RoomRow("B2", "Bungalov 2", "Bungalov 2", 4, 4, 2, 3200.50m),
                new RoomRow("B3", "Bungalov 3", "Bungalov 3", 3, 3, 1, 2800m)
            ], rooms);

        // Fiyat adımı birimin fiyatıyla dolu gelir.
        var prices = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/3");
        Assert.Equal("3200.5", SetupWizardDriver.TryInput(prices, "Types[1].BasePrice"));

        // Aynı adım yeniden kaydedilir: ad/fiyat değişikliği aynı tip ve odaya yazılır, kopya açılmaz.
        page = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2");
        Assert.True(IsChecked(page, "mode-units"));
        var ids = Enumerable.Range(0, 3).Select(i => SetupWizardDriver.TryInput(page, $"Units[{i}].Id")!).ToList();
        Assert.DoesNotContain("0", ids);
        await SetupWizardDriver.StepAsync(owner, 2, Units(
            (ids[0], "Çam Evi", 2, 0, "2500"), (ids[1], "Zeytin Evi", 5, 2, "3600"), (ids[2], "Bungalov 3", 3, 1, "2800")));
        await SetupWizardDriver.StepAsync(owner, 2, Units(
            (ids[0], "Çam Evi", 2, 0, "2500"), (ids[1], "Zeytin Evi", 5, 2, "3600"), (ids[2], "Bungalov 3", 3, 1, "2800")));
        (rooms, types, state) = await ReadAsync(host, hotel);
        Assert.Equal(3, types);
        Assert.Equal(3, rooms.Count);
        Assert.Equal(new RoomRow("B2", "Zeytin Evi", "Zeytin Evi", 5, 5, 2, 3600m), rooms[1]);
        Assert.Equal(ids.Select(int.Parse), state.RoomTypeIds);

        // Bir birim kaldırılır: tipi ve odası silinir, kalanlar aynı kalır.
        var removal = Units((ids[0], "Çam Evi", 2, 0, "2500"), (ids[1], "Zeytin Evi", 5, 2, "3600"), (ids[2], "Bungalov 3", 3, 1, "2800"));
        removal["Units[2].Remove"] = "true";
        await SetupWizardDriver.StepAsync(owner, 2, removal);
        (rooms, types, _) = await ReadAsync(host, hotel);
        Assert.Equal(2, types);
        Assert.Equal(["B1", "B2"], rooms.Select(r => r.Code));

        // Oda tipi girişine geçilirse aynı tipler görünür (her biri 1 oda); kaydetmek kopya açmaz.
        page = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2");
        Assert.Equal("Zeytin Evi", SetupWizardDriver.TryInput(page, "Types[1].Name"));
        Assert.Equal("1", SetupWizardDriver.TryInput(page, "Types[1].Count"));
        await SetupWizardDriver.StepAsync(owner, 2, new()
        {
            ["Mode"] = "types",
            ["Types[0].Id"] = ids[0], ["Types[0].Name"] = "Çam Evi", ["Types[0].Count"] = "1", ["Types[0].BaseGuestCount"] = "2", ["Types[0].Capacity"] = "2",
            ["Types[1].Id"] = ids[1], ["Types[1].Name"] = "Zeytin Evi", ["Types[1].Count"] = "1", ["Types[1].BaseGuestCount"] = "5", ["Types[1].Capacity"] = "5", ["Types[1].MaxChildren"] = "2",
            // Gizli birim bölümündeki boş sayı alanı oda tipi kaydını engellemez.
            ["Units[0].Adults"] = ""
        });
        (rooms, types, state) = await ReadAsync(host, hotel);
        Assert.Equal(2, types);
        Assert.Equal(["Çam Evi", "Zeytin Evi"], rooms.Select(r => r.Name));
        Assert.Equal(SetupWizardState.TypesMode, state.RoomsMode);
        Assert.False(IsChecked(await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2"), "mode-units"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnitValidationErrorsKeepEveryEnteredUnitAndSaveNothing()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "units-invalid");
        using var owner = await OwnerAtStep2Async(host, hotel, "villa");

        var form = Units(("0", "Villa Defne", 4, 2, "5000"), ("0", "", 2, 0, "4000"), ("0", "Villa Lavanta", 0, 9, "0"), ("0", "villa defne", 2, 0, "4500"));
        using var invalid = await IsolatedSaasHost.PostAsync(owner, "/Setup/Step/2", "/Setup/Step/2", form);
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        var html = await invalid.Content.ReadAsStringAsync();
        var errors = SetupWizardDriver.ErrorSummary(html);
        Assert.Contains("2. birim: birim adı zorunludur.", errors);
        Assert.Contains("'Villa Lavanta': yetişkin sayısı 1 ile 12 arasında olmalıdır.", errors);
        Assert.Contains("'Villa Lavanta': çocuk sayısı 0 ile 6 arasında olmalıdır.", errors);
        Assert.Contains("'Villa Lavanta': gecelik fiyat 0'dan büyük olmalıdır.", errors);
        Assert.Contains("Birim adları birbirinden farklı olmalı.", errors);
        Assert.DoesNotContain("field is required", errors);
        Assert.Equal("0", SetupWizardDriver.TryInput(html, "Units[2].Price"));
        // Girilenler yerinde: ad, kişi, fiyat ve seçili giriş biçimi.
        Assert.True(IsChecked(html, "mode-units"));
        Assert.Equal("Villa Defne", SetupWizardDriver.TryInput(html, "Units[0].Name"));
        Assert.Equal("5000", SetupWizardDriver.TryInput(html, "Units[0].Price"));
        Assert.Equal("4", SetupWizardDriver.TryInput(html, "Units[0].Adults"));
        Assert.Equal("Villa Lavanta", SetupWizardDriver.TryInput(html, "Units[2].Name"));
        Assert.Equal("4500", SetupWizardDriver.TryInput(html, "Units[3].Price"));
        Assert.Equal(0, (await ReadAsync(host, hotel)).Types);
        Assert.Contains("Adım 2 / 9", await IsolatedSaasHost.PageAsync(owner, "/Setup"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TypeModeStaysTheDefaultForHotelsAndStillOpensSeveralRoomsPerType()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "units-hotel");
        using var owner = await OwnerAtStep2Async(host, hotel, "hotel");

        var page = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2");
        Assert.True(IsChecked(page, "mode-types"));
        Assert.Equal("Standart Oda", SetupWizardDriver.TryInput(page, "Types[0].Name"));

        // Boş tip adı yalnız Türkçe iletiyle döner (çerçevenin İngilizce "field is required" iletisi yok).
        using (var blank = await IsolatedSaasHost.PostAsync(owner, "/Setup/Step/2", "/Setup/Step/2", new()
        {
            ["Mode"] = "types", ["Types[0].Id"] = "0", ["Types[0].Name"] = "", ["Types[0].Count"] = "2",
            ["Types[0].BaseGuestCount"] = "2", ["Types[0].Capacity"] = "2", ["nav"] = "next"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
            var errors = SetupWizardDriver.ErrorSummary(await blank.Content.ReadAsStringAsync());
            Assert.Contains("1. tip: tip adı zorunludur.", errors);
            Assert.DoesNotContain("field is required", errors);
        }

        // Birim bölümü de gönderilir ama oda tipi seçiliyken yok sayılır.
        await SetupWizardDriver.StepAsync(owner, 2, new()
        {
            ["Mode"] = "types", ["Types[0].Id"] = "0", ["Types[0].Name"] = "Standart Oda", ["Types[0].Count"] = "3",
            ["Types[0].CodePrefix"] = "", ["Types[0].FirstNumber"] = "101", ["Types[0].BaseGuestCount"] = "2", ["Types[0].Capacity"] = "3",
            ["Units[0].Id"] = "0", ["Units[0].Name"] = "Oda 1", ["Units[0].Adults"] = "2", ["Units[0].Price"] = "999"
        });
        var (rooms, types, state) = await ReadAsync(host, hotel);
        Assert.Equal(1, types);
        Assert.Equal(["101", "102", "103"], rooms.Select(r => r.Code));
        Assert.Equal(["Standart Oda 1", "Standart Oda 2", "Standart Oda 3"], rooms.Select(r => r.Name));
        Assert.All(rooms, r => Assert.Equal(0m, r.BasePrice));
        Assert.Equal(SetupWizardState.TypesMode, state.RoomsMode);

        // Çok odalı tip birim olarak düzenlenirse oda sayısı değişmez, "{Tip} {n}" adları yeni adı izler.
        page = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2");
        var typeId = SetupWizardDriver.TryInput(page, "Units[0].Id")!;
        Assert.Equal("3", SetupWizardDriver.TryInput(page, "Units[0].RoomCount"));
        await SetupWizardDriver.StepAsync(owner, 2, Units((typeId, "Deluxe Oda", 3, 1, "1800")));
        (rooms, types, _) = await ReadAsync(host, hotel);
        Assert.Equal(1, types);
        Assert.Equal(["Deluxe Oda 1", "Deluxe Oda 2", "Deluxe Oda 3"], rooms.Select(r => r.Name));
        // Standart kişi (2) oda tipi girişinde azami kişiden (3) düşük girilmişti: korunur.
        Assert.All(rooms, r => Assert.Equal((3, 2, 1, 1800m), (r.Capacity, r.BaseGuestCount, r.MaxChildren, r.BasePrice)));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RulesStepRendersBasicTimesBeforeTheCollapsedOtherRules()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "units-rules");
        using var owner = await OwnerAtStep2Async(host, hotel, "bungalow");
        await SetupWizardDriver.StepAsync(owner, 2, Units(("0", "Bungalov 1", 2, 0, "2000")));
        var prices = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/3");
        // Ek kişi 0 iken boş gösterilir; emekli kahvaltı alanı bulunmaz.
        Assert.DoesNotContain("BreakfastPrice", prices);
        Assert.Equal("", SetupWizardDriver.TryInput(prices, "Types[0].ExtraGuestPrice"));
        await SetupWizardDriver.StepAsync(owner, 3, new()
        {
            ["Types[0].RoomTypeId"] = SetupWizardDriver.TryInput(prices, "Types[0].RoomTypeId")!, ["Types[0].BasePrice"] = "2000",
            ["Types[0].ExtraGuestPrice"] = "", ["Types[0].BreakfastPrice"] = ""
        });

        var rules = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/4");
        var checkIn = rules.IndexOf("id=\"checkin\"", StringComparison.Ordinal);
        var more = rules.IndexOf("id=\"setup-more-rules\"", StringComparison.Ordinal);
        Assert.True(checkIn > 0 && checkIn < rules.IndexOf("id=\"pets\"", StringComparison.Ordinal));
        Assert.True(more > 0 && rules.IndexOf("id=\"noshow\"", StringComparison.Ordinal) > more);
        Assert.DoesNotContain("id=\"setup-more-rules\" open", rules);
        Assert.Equal("15:00", SetupWizardDriver.TryInput(rules, "CheckInTime"));

        // Kapalı bölümdeki alanda hata varsa bölüm açık gelir; temel saatler korunur.
        using var invalid = await IsolatedSaasHost.PostAsync(owner, "/Setup/Step/4", "/Setup/Step/4", new()
        {
            ["CheckInTime"] = "14:30", ["CheckOutTime"] = "10:30", ["PetsPolicy"] = "allowed", ["SmokingPolicy"] = "not_allowed",
            ["VatRate"] = "10", ["AccommodationRate"] = "2", ["RatesConfirmed"] = "true",
            ["FreeCancellationDays"] = "7", ["PrepaymentNights"] = "1", ["NoShowMaxNights"] = "45", ["nav"] = "next"
        });
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        var html = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("id=\"setup-more-rules\" open", html);
        Assert.Equal("14:30", SetupWizardDriver.TryInput(html, "CheckInTime"));
        Assert.Contains("No-show en fazla 0 ile 30 gece arasında olmalıdır.", SetupWizardDriver.ErrorSummary(html));
    }
}

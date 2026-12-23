extern alias WebHost;

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ExpenseAdmin = WebHost::IVA.HotelManagement.Web.Controllers.Admin.ExpenseController;
using ExtraAdmin = WebHost::IVA.HotelManagement.Web.Controllers.Admin.ExtraServiceController;
using LookupAdmin = WebHost::IVA.HotelManagement.Web.Controllers.Admin.LookupController;
using RequirePermission = WebHost::IVA.HotelManagement.Web.Infrastructure.RequirePermissionAttribute;

namespace IVA.HotelManagement.Tests;

// 14.11.2026 (Panel sadeleştirme #12): gider formundan sayfa yenilenmeden kategori ekleme (/Admin/Expense/AddCategory, JSON)
// ve Yeni Ek Hizmet'te isteğe bağlı fiyat + oda seçimi (hizmet seçilen odalara o fiyatla eklenir).
public sealed class ExpenseCategoryInlineAndExtraOfferTests
{
    private sealed record Hotel(Guid Id, string Host, string Email, string OwnerId, int Room);

    private const string ExpenseCreate = "/Admin/Expense/Create", AddCategory = "/Admin/Expense/AddCategory";
    private const string ExtraCreate = "/Admin/ExtraService/Create";

    [Fact]
    public void AddCategoryUsesCategoryEditPermissionAntiforgeryAndPost()
    {
        var method = typeof(ExpenseAdmin).GetMethod(nameof(ExpenseAdmin.AddCategory))!;
        Assert.NotNull(method.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        Assert.Equal("expensecategories.edit", ExpenseAdmin.CategoryEditPermission);
        // Tanım Listeleri → Gider Kategorileri'nin düzenleme izniyle aynı.
        Assert.Equal(ExpenseAdmin.CategoryEditPermission, LookupAdmin.Tabs.Single(t => t.Key == LookupAdmin.ExpenseTab).EditPermission);
        var keys = (string[])typeof(RequirePermission).GetField("_permissionKeys", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(method.GetCustomAttribute<RequirePermission>())!;
        Assert.Equal(ExpenseAdmin.CategoryEditPermission, Assert.Single(keys));
    }

    [Theory]
    [InlineData("Manager", false, true)]   // izin yok → erişim reddi
    [InlineData("Manager", true, false)]
    [InlineData("Admin", false, false)]
    [InlineData("Staff", true, true)]      // Staff bu izni hiç almaz
    public async Task AddCategoryPermissionFilterMatchesCategoryManagement(string role, bool granted, bool denied)
    {
        var services = new ServiceCollection()
            .AddSingleton<IPermissionService>(new Permissions(key => granted && key == ExpenseAdmin.CategoryEditPermission))
            .BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u"), new Claim(ClaimTypes.Role, role)], "test"))
        };
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
        await typeof(ExpenseAdmin).GetMethod(nameof(ExpenseAdmin.AddCategory))!.GetCustomAttribute<RequirePermission>()!.OnAuthorizationAsync(context);
        if (denied) Assert.Contains("AccessDenied", Assert.IsType<RedirectResult>(context.Result).Url);
        else Assert.Null(context.Result);
    }

    [Fact]
    public void ExtraServiceCreatedMessageSaysWhereItIsOffered()
    {
        Assert.Equal("\"Havalimanı transferi\" ek hizmeti eklendi.", ExtraAdmin.CreatedMessage("Havalimanı transferi", 0, 3));
        Assert.Equal("\"Kahvaltı\" ek hizmeti eklendi; tüm odalarda sunuluyor.", ExtraAdmin.CreatedMessage("Kahvaltı", 3, 3));
        Assert.Equal("\"Kahvaltı\" ek hizmeti eklendi; 2 odada sunuluyor.", ExtraAdmin.CreatedMessage("Kahvaltı", 2, 3));
        Assert.Equal("\"Kahvaltı\" ek hizmeti eklendi; 1 odada sunuluyor.", ExtraAdmin.CreatedMessage("Kahvaltı", 1, 1));
        Assert.Equal("\"Yakıt\" kategorisi pasife alındı.", LookupAdmin.CategoryMessage(" Yakıt ", "pasife alındı"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExpenseFormAddsCategoryInlineWithinTheHotelAndKeepsRules()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "gider-hizli-a");
        var b = await HotelAsync(host, "gider-hizli-b");
        await using (var scope = await TenantScopeAsync(host, a))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ExpenseCategories.RemoveRange(db.ExpenseCategories);
            db.ExpenseCategories.Add(new ExpenseCategory { Name = "Eski", SortOrder = 50, IsActive = false });
            await db.SaveChangesAsync();
        }
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);

        // Hiç aktif kategori yok: form yine kullanılır, ekleme kutusu açık gelir.
        var form = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, ExpenseCreate));
        Assert.Contains("Henüz gider kategorisi yok. İlk kategoriyi buradan ekleyin", form);
        Assert.Matches("<div class=\"expense-category-add\" id=\"expenseCategoryAdd\" data-url=\"/Admin/Expense/AddCategory\">", form);
        Assert.Contains("/js/pages/admin-expense-form.js", form);
        Assert.DoesNotContain("name=\"name\"", form); // ad kutusu gider formuyla gönderilmez

        // Antiforgery: belirteçsiz istek reddedilir, kayıt olmaz.
        using (var csrf = await owner.PostAsync(AddCategory, new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "Yakıt" })))
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        Assert.DoesNotContain("Yakıt", await NamesAsync(host, a));

        // Boş / uzun ad: alan mesajı (JSON), kayıt olmaz.
        foreach (var (name, message) in new[] { ("  ", "Kategori adı zorunludur."), (new string('ğ', 101), "Kategori adı en fazla 100 karakter olabilir.") })
        {
            var (status, json) = await AddAsync(owner, name);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.False(json.GetProperty("ok").GetBoolean());
            Assert.Equal(message, json.GetProperty("error").GetString());
        }

        // Ekleme: yeni kategori döner, otelin listesinin sonuna, aktif.
        int yakit;
        {
            var (status, json) = await AddAsync(owner, "  Yakıt ");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(json.GetProperty("ok").GetBoolean());
            Assert.Equal("Yakıt", json.GetProperty("name").GetString());
            Assert.Equal("\"Yakıt\" kategorisi eklendi.", json.GetProperty("message").GetString());
            yakit = json.GetProperty("id").GetInt32();
        }
        await using (var scope = await TenantScopeAsync(host, a))
        {
            var saved = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ExpenseCategories.SingleAsync(c => c.Id == yakit);
            Assert.True(saved.IsActive);
            Assert.Equal(60, saved.SortOrder);
            Assert.Equal(a.Id, saved.TenantId);
        }

        // Aynı ad: alan mesajı; pasif aynı ad ayrıca söylenir.
        Assert.Equal("Bu isimde bir gider kategorisi zaten var.", (await AddAsync(owner, "Yakıt")).Json.GetProperty("error").GetString());
        Assert.Contains("pasif bir gider kategorisi var", (await AddAsync(owner, "Eski")).Json.GetProperty("error").GetString());
        Assert.Equal(1, (await NamesAsync(host, a)).Count(n => n == "Yakıt"));

        // Otel kapsamı: B'nin listesi değişmez, B aynı adı kendi listesine ekleyebilir; A'nın kategorisi B'de seçilemez.
        Assert.DoesNotContain("Yakıt", await NamesAsync(host, b));
        using var other = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(other, b.Email);
        Assert.DoesNotContain($"value=\"{yakit}\"", await IsolatedSaasHost.PageAsync(other, ExpenseCreate));
        Assert.Equal(HttpStatusCode.OK, (await AddAsync(other, "Yakıt")).Status);
        Assert.Equal(1, (await NamesAsync(host, b)).Count(n => n == "Yakıt"));

        // Yeni kategori formda listede ve gider onunla kaydedilir.
        form = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, ExpenseCreate));
        Assert.Contains($"<option value=\"{yakit}\">Yakıt</option>", form);
        Assert.Contains("id=\"expenseCategoryToggle\"", form);
        Assert.Matches("id=\"expenseCategoryAdd\" data-url=\"/Admin/Expense/AddCategory\" hidden", form);
        var expense = new Dictionary<string, string>
        {
            ["Date"] = DateTime.Today.ToString("yyyy-MM-dd"), ["Amount"] = "120.50", ["Description"] = "Jeneratör yakıtı",
            ["ExpenseCategoryId"] = yakit.ToString()
        };
        using (var saved = await IsolatedSaasHost.PostAsync(owner, ExpenseCreate, ExpenseCreate, expense))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);

        // Pasif kategoriyle kayıt: hata alanın altında, girilen açıklama formda kalır.
        await using (var scope = await TenantScopeAsync(host, a))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.ExpenseCategories.SingleAsync(c => c.Id == yakit)).IsActive = false;
            await db.SaveChangesAsync();
        }
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, ExpenseCreate, ExpenseCreate, expense))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("<span class=\"field-error\" id=\"expenseCategoryError\">Geçerli bir gider kategorisi seçmelisiniz.</span>", html);
            Assert.Contains("Jeneratör yakıtı", html);
        }

        // Tanım Listeleri: gider kategorisi mesajları ne olduğunu söyler.
        using (var updated = await IsolatedSaasHost.PostAsync(owner, "/Admin/Lookup?tab=expense-categories", "/Admin/Lookup/Update/" + yakit, new()
               { ["tab"] = "expense-categories", ["name"] = "Yakıt", ["sortOrder"] = "60", ["isActive"] = "true", ["wasActive"] = "false" }))
            Assert.Equal(HttpStatusCode.Redirect, updated.StatusCode);
        var lookups = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Lookup?tab=expense-categories"));
        Assert.Equal([("success", "\"Yakıt\" kategorisi aktif edildi.")], ToastNotificationTests.Toasts(lookups));

        // Staff: ekleme reddedilir (erişim reddi), kayıt olmaz.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var member = await db.TenantMemberships.SingleAsync(m => m.TenantId == a.Id && m.UserId == a.OwnerId);
            member.Role = TenantRole.Staff;
            await db.SaveChangesAsync();
        }
        using var staff = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(staff, a.Email);
        var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(staff, "/Admin/Calendar"), "__RequestVerificationToken");
        using (var denied = await staff.PostAsync(AddCategory, new FormUrlEncodedContent(new Dictionary<string, string>
               { ["name"] = "Personel", ["__RequestVerificationToken"] = token })))
        {
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString);
        }
        Assert.DoesNotContain("Personel", await NamesAsync(host, a));
    }

    // Gider Düzenle: giderin kayıtlı kategorisi sonradan pasife alındıysa "(pasif)" etiketiyle seçili görünür ve değiştirilmeden
    // kaydedilebilir; başka bir giderde yeni seçim olarak pasif kategori reddedilir (hata alanın altında). Yeni Gider'de görünmez.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExpenseEditKeepsItsPassiveCategoryButRejectsChoosingOne()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "gider-pasif");
        int eski, bakim, first, second;
        await using (var scope = await TenantScopeAsync(host, a))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var e = new ExpenseCategory { Name = "Eski", SortOrder = 10, IsActive = true };
            var b = new ExpenseCategory { Name = "Bakım", SortOrder = 20, IsActive = true };
            db.ExpenseCategories.AddRange(e, b);
            await db.SaveChangesAsync();
            var x1 = new Expense { Date = DateTime.Today, Amount = 100, Description = "Eski gider", ExpenseCategoryId = e.Id };
            var x2 = new Expense { Date = DateTime.Today, Amount = 200, Description = "Bakım gideri", ExpenseCategoryId = b.Id };
            db.Expenses.AddRange(x1, x2);
            await db.SaveChangesAsync();
            e.IsActive = false;
            await db.SaveChangesAsync();
            (eski, bakim, first, second) = (e.Id, b.Id, x1.Id, x2.Id);
        }
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);

        Assert.DoesNotContain($"value=\"{eski}\"", await IsolatedSaasHost.PageAsync(owner, ExpenseCreate));
        var edit = "/Admin/Expense/Edit/" + first;
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, edit));
        Assert.Contains($"<option value=\"{eski}\" selected=\"selected\">Eski (pasif)</option>", page);
        Assert.Contains($"<option value=\"{bakim}\">Bakım</option>", page);

        Dictionary<string, string> Form(decimal amount, string description, int category) => new()
        {
            ["Date"] = DateTime.Today.ToString("yyyy-MM-dd"), ["Amount"] = amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Description"] = description, ["ExpenseCategoryId"] = category.ToString()
        };

        // Değiştirmeden kaydedilen pasif kategori korunur; diğer alan güncellenir.
        using (var saved = await IsolatedSaasHost.PostAsync(owner, edit, edit, Form(150.75m, "Eski gider (düzeltildi)", eski)))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);

        // Başka giderde pasif kategori yeni seçim olamaz: hata alanın altında, kayıt değişmez.
        var other = "/Admin/Expense/Edit/" + second;
        Assert.DoesNotContain($"value=\"{eski}\"", await IsolatedSaasHost.PageAsync(owner, other));
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, other, other, Form(250, "Bakım gideri", eski)))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("<span class=\"field-error\" id=\"expenseCategoryError\">Geçerli bir gider kategorisi seçmelisiniz.</span>", html);
            Assert.DoesNotContain("Eski (pasif)", html);
        }

        await using (var scope = await TenantScopeAsync(host, a))
        {
            var rows = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Expenses.AsNoTracking().ToDictionaryAsync(x => x.Id);
            Assert.Equal((eski, 150.75m, "Eski gider (düzeltildi)"), (rows[first].ExpenseCategoryId, rows[first].Amount, rows[first].Description));
            Assert.Equal((bakim, 200m), (rows[second].ExpenseCategoryId, rows[second].Amount));
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceCreateCanOfferThePriceInChosenRooms()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "ek-teklif-a");
        var b = await HotelAsync(host, "ek-teklif-b");
        foreach (var hotel in new[] { a, b })
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic extras", [ModuleKeys.ExtraServices]);
        int second, third;
        await using (var scope = await TenantScopeAsync(host, a))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r2 = new Room { Name = "Bungalov Çam", RoomCode = "102", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            var r3 = new Room { Name = "Bungalov Deniz", RoomCode = "103", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            db.Rooms.AddRange(r2, r3);
            await db.SaveChangesAsync();
            (second, third) = (r2.Id, r3.Id);
        }
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);

        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, ExtraCreate));
        Assert.Contains("Fiyat ve odalar", page);
        Assert.Contains("Tüm odalar (3)", page);
        Assert.Contains($"id=\"esOfferRoom-{second}\"", page);
        Assert.DoesNotContain($"id=\"esOfferRoom-{b.Room}\"", page);

        Dictionary<string, string> Form(string name, string? price = null, string rooms = "all", params int[] ids)
        {
            var form = new Dictionary<string, string>
            {
                ["PricingType"] = "2", ["IsActive"] = "true", ["SortOrder"] = "0", ["IconClass"] = "bi bi-car-front",
                ["Translations[0].LanguageCode"] = "tr", ["Translations[0].Name"] = name,
                ["Translations[1].LanguageCode"] = "en", ["Translations[1].Name"] = "",
                ["Translations[2].LanguageCode"] = "ar", ["Translations[2].Name"] = "", ["offerRooms"] = rooms
            };
            if (price != null) form["offerPrice"] = price;
            for (var i = 0; i < ids.Length; i++) form[$"offerRoomIds[{i}]"] = ids[i].ToString();
            return form;
        }

        // Hatalar alanın altında, girilenler formda kalır, hiçbir şey kaydedilmez.
        var cases = new (Dictionary<string, string> Form, string Field, string Message)[]
        {
            (Form("Kahvaltı", null, "selected", second), "esOfferPriceError", "Seçtiğiniz odalarda sunmak için fiyat yazın (ücretsizse 0)."),
            (Form("Kahvaltı", "12,5", "all"), "esOfferPriceError", "Fiyat sıfır veya pozitif"),
            (Form("Kahvaltı", "450", "selected"), "esOfferRoomsError", "En az bir oda seçin ya da Tüm odalar'ı işaretleyin."),
            (Form("Kahvaltı", "450", "selected", second, b.Room), "esOfferRoomsError", "Seçilen odalardan biri bulunamadı."),
        };
        var inactive = Form("Kahvaltı", "450", "all"); inactive["IsActive"] = "false";
        cases = [.. cases, (inactive, "esOfferPriceError", "Pasif ek hizmet odalarda sunulmaz.")];
        foreach (var (form, field, message) in cases)
        {
            using var rejected = await IsolatedSaasHost.PostAsync(owner, ExtraCreate, ExtraCreate, form);
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Matches($"<span class=\"field-error\" id=\"{field}\">{System.Text.RegularExpressions.Regex.Escape(message)}", html);
            Assert.Contains("value=\"Kahvaltı\"", html);
            if (form.TryGetValue("offerPrice", out var price)) Assert.Contains($"value=\"{price}\"", html);
            if (form["offerRooms"] == "selected") Assert.Matches("id=\"esOfferSelected\"\\s+value=\"selected\" checked", html);
            Assert.Empty(await ExtrasAsync(host, a));
        }

        // Tüm odalar: üç odaya aynı fiyatla; mesaj ne olduğunu söyler, liste yeni satıra iner.
        using (var saved = await IsolatedSaasHost.PostAsync(owner, ExtraCreate, ExtraCreate, Form("Havalimanı transferi", "450", "all")))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Matches("#es-\\d+$", saved.Headers.Location!.OriginalString);
        }
        var list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ExtraService"));
        Assert.Equal([("success", "\"Havalimanı transferi\" ek hizmeti eklendi; tüm odalarda sunuluyor.")], ToastNotificationTests.Toasts(list));

        // Seçtiğim odalar: yalnız seçilen oda; fiyatsız: odasız (eskisi gibi).
        using (var saved = await IsolatedSaasHost.PostAsync(owner, ExtraCreate, ExtraCreate, Form("Kahvaltı", "120.25", "selected", third)))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ExtraService"));
        Assert.Equal([("success", "\"Kahvaltı\" ek hizmeti eklendi; 1 odada sunuluyor.")], ToastNotificationTests.Toasts(list));
        using (var saved = await IsolatedSaasHost.PostAsync(owner, ExtraCreate, ExtraCreate, Form("Bisiklet", "", "all")))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ExtraService"));
        Assert.Equal([("success", "\"Bisiklet\" ek hizmeti eklendi.")], ToastNotificationTests.Toasts(list));

        var extras = await ExtrasAsync(host, a);
        var transfer = extras.Single(e => e.Name == "Havalimanı transferi");
        Assert.Equal(new[] { (a.Room, 450m), (second, 450m), (third, 450m) }, transfer.Rooms);
        Assert.Equal(new[] { (third, 120.25m) }, extras.Single(e => e.Name == "Kahvaltı").Rooms);
        Assert.Empty(extras.Single(e => e.Name == "Bisiklet").Rooms);
        Assert.Empty(await ExtrasAsync(host, b));

        // Oda başına fiyat eski yoldan değişmeye devam eder.
        int assignment;
        await using (var scope = await TenantScopeAsync(host, a))
            assignment = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomExtraServices
                .SingleAsync(x => x.RoomId == second && x.ExtraService.Name == "Havalimanı transferi")).Id;
        var roomPage = "/Admin/ExtraService/RoomAssign/" + second;
        using (var updated = await IsolatedSaasHost.PostAsync(owner, roomPage, "/Admin/ExtraService/RoomAssignUpdate", new()
               { ["roomId"] = second.ToString(), ["roomExtraServiceId"] = assignment.ToString(), ["price"] = "500" }))
            Assert.Equal(HttpStatusCode.Redirect, updated.StatusCode);
        Assert.Equal(new[] { (a.Room, 450m), (second, 500m), (third, 450m) },
            (await ExtrasAsync(host, a)).Single(e => e.Name == "Havalimanı transferi").Rooms);

        // Kanal kilidi meşgulken: 409, mesaj formda, ne hizmet ne oda satırı yazılır.
        await using (var scope = await TenantScopeAsync(host, a))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using var gate = new ChannexDatabaseLock(db);
            await gate.AcquireAsync(CancellationToken.None);
            using var busy = await IsolatedSaasHost.PostAsync(owner, ExtraCreate, ExtraCreate, Form("Masaj", "300", "all"));
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            var html = WebUtility.HtmlDecode(await busy.Content.ReadAsStringAsync());
            Assert.Contains(WebHost::IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice.Busy, html);
            Assert.DoesNotContain("Başka bir Channex işlemi", html);
            Assert.Contains("value=\"Masaj\"", html);
        }
        Assert.DoesNotContain(await ExtrasAsync(host, a), e => e.Name == "Masaj");
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json)> AddAsync(HttpClient client, string name)
    {
        var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, ExpenseCreate), "__RequestVerificationToken");
        using var request = new HttpRequestMessage(HttpMethod.Post, AddCategory)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = name, ["__RequestVerificationToken"] = token })
        };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("Accept", "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, json.RootElement.Clone());
    }

    private static async Task<List<string>> NamesAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ExpenseCategories.Select(c => c.Name).ToListAsync();
    }

    private static async Task<List<(string Name, (int Room, decimal Price)[] Rooms)>> ExtrasAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.ExtraServices.Include(e => e.RoomExtraServices).OrderBy(e => e.Id).ToListAsync();
        return rows.Select(e => (e.Name, e.RoomExtraServices.OrderBy(r => r.RoomId).Select(r => (r.RoomId, r.Price)).ToArray())).ToList();
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope;
    }

    private static async Task<Hotel> HotelAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
            slug, "Synthetic " + slug, slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { Name = "Synthetic " + slug, RoomCode = "101", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var owner = await db.TenantMemberships.SingleAsync(m => m.TenantId == result.Tenant.Id);
        return new(result.Tenant.Id, domain.Host, slug + "@example.test", owner.UserId, room.Id);
    }

    private sealed class Permissions(Func<string, bool> can) : IPermissionService
    {
        public Task<bool> HasPermissionAsync(string roleName, string permissionKey) => Task.FromResult(can(permissionKey));
        public Task<List<Permission>> GetAllPermissionsAsync() => throw new NotSupportedException();
        public Task<List<RolePermission>> GetRolePermissionsAsync(string roleName) => throw new NotSupportedException();
        public Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted) => throw new NotSupportedException();
        public Task ResetRolePermissionsToDefaultsAsync(string roleName) => throw new NotSupportedException();
        public Task SeedPermissionsAsync() => throw new NotSupportedException();
    }
}

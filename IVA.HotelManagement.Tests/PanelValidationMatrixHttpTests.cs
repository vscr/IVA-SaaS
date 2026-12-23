using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task MainPanelErrorFormsStayTurkishAndKeepBothTenantsUnchangedForOwnerAdministratorAndStaff()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "validation-a"); var b = await HotelAsync(host, "validation-b");
        await DownloadFixtureAsync(host, a, "MATRIX_A", 1); await DownloadFixtureAsync(host, b, "MATRIX_B", 10);
        var catalog = await RoomFormCatalog(host, a);
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantCatalogService>()
                .SetModulesAsync(a.Id, "Synthetic form validation", [IVA.HotelManagement.Core.Constants.ModuleKeys.Agency, IVA.HotelManagement.Core.Constants.ModuleKeys.ExtraServices]);
        int ownCategory, foreignCategory;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            ownCategory = await db.ExpenseCategories.IgnoreQueryFilters().Where(c => c.TenantId == a.Id).Select(c => c.Id).SingleAsync();
            foreignCategory = await db.ExpenseCategories.IgnoreQueryFilters().Where(c => c.TenantId == b.Id).Select(c => c.Id).SingleAsync();
        }
        using var client = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(client, a.Email);
        var before = await DownloadDigestAsync(host);
        const string reservation = "/Admin/ReservationManagement/Create", expense = "/Admin/Expense/Create", agency = "/Admin/Agency/Create";
        var room = $"/Admin/RoomManagement/Edit/{a.Room}";
        // Acente A-a: yeni acente formu /Admin/Agency?new=1 çekmecesinde; POST adresi aynı.
        string PageOf(string path) => path == agency ? "/Admin/Agency?new=1" : path;
        var observations = new List<object>();
        var held = new Dictionary<string, Dictionary<string, string>>();
        foreach (var role in new[] { TenantRole.Owner, TenantRole.Administrator })
        {
            if (role != TenantRole.Owner) await MembershipAndLoginAsync(host, a, client, role);
            var cases = new List<(string Name, string Path, Dictionary<string,string> Body, string Message)>();
            foreach (var issue in new[] { "empty", "long", "date", "reverse", "conflict", "notes", "foreign", "count" })
            {
                var form = PanelPlanForm(a, null); form["ChildCount"] = "0"; form.Remove("ChildAges");
                form["CheckInDate"] = Day.AddDays(20).ToString("yyyy-MM-dd"); form["CheckOutDate"] = Day.AddDays(22).ToString("yyyy-MM-dd");
                var message = "";
                switch (issue)
                {
                    case "empty": form["GuestName"] = ""; message = "Ad Soyad zorunludur."; break;
                    case "long": form["GuestName"] = new string('ğ', 151); message = "Ad Soyad en fazla 150 karakter olabilir."; break;
                    case "date": form["CheckInDate"] = "invalid-date"; message = "Geçerli bir"; break;
                    case "reverse": form["CheckOutDate"] = Day.ToString("yyyy-MM-dd"); message = "tarihi"; break;
                    case "conflict": form["CheckInDate"] = Day.ToString("yyyy-MM-dd"); form["CheckOutDate"] = Day.AddDays(2).ToString("yyyy-MM-dd"); message = "oda"; break;
                    case "notes": form["Notes"] = new string('ş', 1001); message = "Notlar en fazla 1000 karakter olabilir."; break;
                    case "foreign": form["RoomId"] = b.Room.ToString(); message = "Oda"; break;
                    case "count": form["GuestCount"] = "invalid-count"; message = "Geçerli bir"; break;
                }
                cases.Add(("reservation-" + issue, reservation, form, message));
            }
            foreach (var issue in new[] { "empty", "long", "count", "amount" })
            {
                var form = RoomHttpForm(a.Room, IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, room), "Options.Version"), catalog);
                var message = "";
                if (issue == "empty") { form["Name"] = ""; message = "Oda adı"; }
                if (issue == "long") { form["Description"] = new string('ğ', 4001); message = "4000"; }
                if (issue == "count") { form["Capacity"] = "invalid-count"; message = "Geçerli bir"; }
                if (issue == "amount") { form["BasePrice"] = "1,000.25"; message = "Geçerli bir sayı"; }
                cases.Add(("room-" + issue, room, form, message));
            }
            foreach (var issue in new[] { "empty", "long", "date", "amount", "foreign" })
            {
                var form = new Dictionary<string,string> { ["Date"] = Day.ToString("yyyy-MM-dd"), ["Amount"] = "10.25", ["Description"] = "İğdır deneme gideri", ["ExpenseCategoryId"] = ownCategory.ToString() };
                var message = "";
                if (issue == "empty") { form["Description"] = ""; message = "Açıklama zorunludur."; }
                if (issue == "long") { form["Description"] = new string('ş', 501); message = "Açıklama en fazla 500 karakter olabilir."; }
                if (issue == "date") { form["Date"] = "invalid-date"; message = "Geçerli bir"; }
                if (issue == "amount") { form["Amount"] = "1,000.25"; message = "Geçerli bir sayı"; }
                if (issue == "foreign") { form["ExpenseCategoryId"] = foreignCategory.ToString(); message = "Kategori"; }
                cases.Add(("expense-" + issue, expense, form, message));
            }
            cases.Add(("agency-empty", agency, new() { ["Name"] = "", ["IsActive"] = "true" }, "Acente adı zorunludur."));
            cases.Add(("agency-long", agency, new() { ["Name"] = new string('ğ', 201), ["IsActive"] = "true" }, "Acente adı en fazla 200 karakter olabilir."));
            var extraBlank = ExtraCatalogForm("");
            cases.Add(("extra-empty", ExtraIndex + "/Create", extraBlank, "Türkçe ek hizmet adı zorunludur."));
            foreach (var entry in cases)
            {
                using var response = await IsolatedSaasHost.PostAsync(client, PageOf(entry.Path), entry.Path, entry.Body);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var rawHtml = await response.Content.ReadAsStringAsync();
                await CapturePanelFormCase(role.ToString().ToLowerInvariant() + "-" + entry.Name, rawHtml);
                var html = WebUtility.HtmlDecode(rawHtml);
                Assert.Contains(entry.Message, html, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("The value", html); Assert.DoesNotContain("The field", html);
                Assert.DoesNotContain("field is required", html);
                Assert.Equal(before, await DownloadDigestAsync(host));
                observations.Add(new { role = role.ToString(), entry.Name, status = (int)response.StatusCode, turkishError = true, sourceUnchanged = true });
                held[entry.Path] = new(entry.Body) { ["__RequestVerificationToken"] = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, PageOf(entry.Path)), "__RequestVerificationToken") };
            }
            if (role == TenantRole.Administrator)
                using (var denied = await client.GetAsync("/Admin/Personnel")) Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        await MembershipAndLoginAsync(host, a, client, TenantRole.Staff);
        foreach (var entry in held)
        {
            using (var denied = await client.GetAsync(entry.Key)) AssertAccessDenied(denied);
            using (var denied = await client.PostAsync(entry.Key, new FormUrlEncodedContent(entry.Value))) AssertAccessDenied(denied);
        }
        var deniedHtml = await IsolatedSaasHost.PageAsync(client, "/Admin/AccessDenied");
        await CapturePanelFormCase("staff-access-denied", deniedHtml);
        Assert.Equal(before, await DownloadDigestAsync(host));
        await EvidenceAsync("main-panel-form-errors-d94", new { observations, staffHeldWritesDenied = held.Count, tenants = 2, sourceBusinessDataUnchanged = true });
    }

    private static Task CapturePanelFormCase(string name, string html)
    {
        var configured = Environment.GetEnvironmentVariable("IVA_FORM_CAPTURE_ROOT");
        if (string.IsNullOrEmpty(configured)) return Task.CompletedTask;
        var expected = Path.Combine(IsolatedSaasHost.FindRepository(), "tmp", "saas-readiness", "role-form-d94", "captured");
        if (Path.GetFullPath(configured) != expected || !System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9-]+$"))
            throw new InvalidOperationException("Unexpected private form capture target.");
        Directory.CreateDirectory(expected);
        return File.WriteAllTextAsync(Path.Combine(expected, name + ".html"), html);
    }
}

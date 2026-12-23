using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformBillingRecordsIdempotentCollectionsAndReversalsBehindOwnerMfaCsrfAndHostBoundaries()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "billing-http-a"); var b = await HotelAsync(host, "billing-http-b");
        var page = $"/Platform/{a.Id}/Billing";
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync(page)).StatusCode);
        using var pendingMfa = host.Client(IsolatedSaasHost.PlatformHost);
        using (var password = await IsolatedSaasHost.PostAsync(pendingMfa, "/Platform/Login", "/Platform/Login",
            new() { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = IsolatedSaasHost.Password }))
            Assert.Equal("/Platform/TwoFactor", password.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, (await pendingMfa.GetAsync(page)).StatusCode);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var missing = await IsolatedSaasHost.PageAsync(platform, page);
        Assert.Contains("lisans tanımlayın", WebUtility.HtmlDecode(missing));
        Assert.DoesNotContain("name=\"ExpectedSubscriptionRevision\"", missing);
        using var hotel = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(hotel, a.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await hotel.GetAsync(page)).StatusCode);
        using var nonOwner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.AssertPlatformLoginRejectedAsync(nonOwner, a.Email);
        using (var denied = await nonOwner.GetAsync(page))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Equal("/Platform/Login", denied.Headers.Location!.AbsolutePath); }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider; var actor = (await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            await sp.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(new(2026, 1, 1), new(2026, 12, 31), 1999.95m, SubscriptionState.Suspended, 0, "Synthetic suspended license"), actor.Id);
        }
        var formPage = await IsolatedSaasHost.PageAsync(platform, page);
        // 15.11.2026: aynı POST alanları; tarih otelin bugünüyle sınırlı, dönem ücreti hızlı doldurma ve ortak tarih modülü.
        Assert.Equal("1", IsolatedSaasHost.Input(formPage, "ExpectedSubscriptionRevision"));
        Assert.Equal("TRY", IsolatedSaasHost.Input(formPage, "Currency"));
        Assert.Matches(@"<input id=""OccurredOn"" name=""OccurredOn"" type=""date"" value=""(\d{4}-\d{2}-\d{2})"" max=""\1""", formPage);
        Assert.Contains("name=\"Amount\"", formPage); Assert.Contains("name=\"Method\"", formPage); Assert.Contains("name=\"Note\"", formPage);
        Assert.Contains("data-fill-amount=\"1999.95\"", formPage);
        Assert.Contains("data-period-start=\"2026-01-01\"", formPage);
        Assert.Contains("/js/license-dates.js", formPage); Assert.Contains("/js/pages/platform-billing.js", formPage);
        Assert.Contains("id=\"billing-last\"", formPage); Assert.Contains("id=\"billing-fee\"", formPage);
        var operation = Guid.Parse(IsolatedSaasHost.Input(formPage, "OperationId"));
        var form = BillingForm(operation, "1999.95", IsolatedSaasHost.Input(formPage, "OccurredOn"));
        using (var noCsrf = await platform.PostAsync(page + "/Collect", new FormUrlEncodedContent(form))) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var wrongHost = await hotel.PostAsync(page + "/Collect", new FormUrlEncodedContent(form))) Assert.Equal(HttpStatusCode.NotFound, wrongHost.StatusCode);
        var invalid = BillingForm(Guid.NewGuid(), "1,23", form["OccurredOn"]);
        // 22.11.2026 Post/Redirect/Get: a refusal returns to the statement's GET address at the error summary; the typed
        // values and the error come back once, and a later plain visit is clean.
        var refusedPage = await DeniedPageAsync(platform, page, invalid, "Geçerli tahsilat tutarı");
        Assert.Contains("value=\"1,23\"", refusedPage);
        Assert.Equal(invalid["OperationId"], IsolatedSaasHost.Input(refusedPage, "OperationId"));
        Assert.DoesNotContain("Geçerli tahsilat tutarı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, page)));
        var currency = BillingForm(Guid.NewGuid(), "20", form["OccurredOn"]); currency["Currency"] = "EUR";
        await DeniedPageAsync(platform, page, currency, "yalnız TL");
        for (var i = 0; i < 2; i++)
            using (var saved = await IsolatedSaasHost.PostAsync(platform, page, page + "/Collect", form)) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Guid entry;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var saved = await db.PlatformCollections.SingleAsync(); entry = saved.Id;
            Assert.Equal(1999.95m, saved.Amount); Assert.Equal(operation, saved.OperationId);
        }
        var rendered = await IsolatedSaasHost.PageAsync(platform, page);
        Assert.Contains("data-entry-id=\"" + entry, rendered); Assert.Contains("billing-net", rendered);
        Assert.Contains($"id=\"billing-last\">{DateOnly.Parse(form["OccurredOn"], System.Globalization.CultureInfo.InvariantCulture):dd.MM.yyyy}<", rendered);
        var longReason = new Dictionary<string, string> { ["OperationId"] = Guid.NewGuid().ToString(), ["EntryId"] = entry.ToString(), ["Reason"] = new string('r', 501) };
        using (var refused = await IsolatedSaasHost.PostAsync(platform, page, page + "/Reverse", longReason))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.Equal(page + "#billing-errors", refused.Headers.Location?.OriginalString);
        }
        var refusedReverse = await IsolatedSaasHost.PageAsync(platform, page);
        Assert.Contains($"id=\"billing-reverse-{entry}\" open=\"open\"", refusedReverse);
        Assert.Contains(">" + new string('r', 501) + "</textarea>", refusedReverse);
        var reverseForm = new Dictionary<string, string> { ["OperationId"] = Guid.NewGuid().ToString(), ["EntryId"] = entry.ToString(), ["Reason"] = "Synthetic correction" };
        using (var noCsrf = await platform.PostAsync(page + "/Reverse", new FormUrlEncodedContent(reverseForm))) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        for (var i = 0; i < 2; i++)
            using (var reversed = await IsolatedSaasHost.PostAsync(platform, page, page + "/Reverse", reverseForm)) Assert.Equal(HttpStatusCode.Redirect, reversed.StatusCode);
        var changed = BillingForm(operation, "1", form["OccurredOn"]);
        await DeniedPageAsync(platform, page, changed, "farklı bilgilerle");
        using var statementResponse = await platform.GetAsync(page);
        Assert.True(statementResponse.Headers.CacheControl!.NoStore);
        var statementHtml = await statementResponse.Content.ReadAsStringAsync();
        Assert.Contains("Geri alındı", WebUtility.HtmlDecode(statementHtml));
        // Ters kayıt ve geri alınan satır işaretli; kayıt zamanı otel saatinde, UTC başlıkta; tek tahsilat geri alındığı için "son tahsilat" yok.
        Assert.Contains("class=\"is-reversal\"", statementHtml); Assert.Contains("class=\"is-reversed\"", statementHtml);
        Assert.Contains("Ters kayıt", WebUtility.HtmlDecode(statementHtml));
        Assert.Contains("data-confirm=", rendered);
        Assert.Matches(@"<time datetime=""\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z"" title=""UTC \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}"">", statementHtml);
        Assert.Contains("Europe/Istanbul saat diliminde", WebUtility.HtmlDecode(statementHtml));
        Assert.Contains("id=\"billing-last\">—<", WebUtility.HtmlDecode(statementHtml));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider; var db = sp.GetRequiredService<ApplicationDbContext>();
            var statement = await sp.GetRequiredService<PlatformBillingService>().StatementAsync(a.Id);
            Assert.Equal(0, statement.Net); Assert.Equal(2, statement.TotalRows); Assert.Equal(1999.95m, statement.Reversed);
            Assert.Null(statement.LastCollectedOn);
            Assert.Empty((await sp.GetRequiredService<PlatformBillingService>().StatementAsync(b.Id)).Entries);
            var license = await db.TenantSubscriptions.SingleAsync(); Assert.Equal(SubscriptionState.Suspended, license.State); Assert.Equal(1, license.Revision);
            Assert.Single(await db.TenantSubscriptionChanges.ToListAsync()); Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
            Assert.All(await db.Tenants.ToListAsync(), t => Assert.True(t.IsActive));
        }
        Assert.Contains("data-readonly=\"true\"", await IsolatedSaasHost.PageAsync(hotel, "/Admin/RoomManagement/Edit/" + a.Room));
        Assert.Equal(HttpStatusCode.OK, (await hotel.GetAsync("/Admin/Cash/Excel")).StatusCode);
    }

    private static async Task<string> DeniedPageAsync(HttpClient platform, string page, Dictionary<string, string> form, string error)
    {
        using (var denied = await IsolatedSaasHost.PostAsync(platform, page, page + "/Collect", form))
        {
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal(page + "#billing-errors", denied.Headers.Location?.OriginalString);
        }
        var html = await IsolatedSaasHost.PageAsync(platform, page);
        Assert.Contains("id=\"billing-errors\"", html);
        Assert.Contains(error, WebUtility.HtmlDecode(html));
        return html;
    }

    private static Dictionary<string, string> BillingForm(Guid operation, string amount, string day) => new()
    {
        ["OperationId"] = operation.ToString(), ["ExpectedSubscriptionRevision"] = "1", ["OccurredOn"] = day,
        ["Amount"] = amount, ["Currency"] = "TRY", ["Method"] = "BankTransfer", ["Note"] = "Synthetic receipt reference"
    };
}

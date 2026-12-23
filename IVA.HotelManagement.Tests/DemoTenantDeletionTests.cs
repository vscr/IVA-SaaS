extern alias WebHost;

using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Platformda Demo/Canlı ayrımı ve Demo otelin tamamen silinmesi (06.11.2026).
public sealed class DemoTenantDeletionTests
{
    private static ApplicationDbContext NpgsqlModelOnly() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=localhost;Database=model_only").Options);

    private static ApplicationDbContext InMemory() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    // ---- Model-based scope: a new hotel table can never be left out of deletion ----

    [Fact]
    public void Every_table_with_TenantId_is_in_the_delete_scope_and_order()
    {
        using var db = NpgsqlModelOnly();
        var scoped = TenantDeletionService.ScopedTables(db.Model);
        var expected = db.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") != null)
            .Select(t => t.GetTableName()!).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, scoped.Select(t => t.Name).ToArray());
        // Every hotel business entity (ITenantOwned) plus the hotel's domain and memberships.
        var owned = typeof(ITenantOwned).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ITenantOwned).IsAssignableFrom(t))
            .Select(t => db.Model.FindEntityType(t)).Where(t => t != null).Select(t => t!.GetTableName()!);
        Assert.Superset(owned.Append("TenantDomains").Append("TenantMemberships").Append("TenantIntegrationCredentials").ToHashSet(),
            scoped.Select(t => t.Name).ToHashSet());
        // The audit table must stay outside the hotel scope so it survives the deletion.
        Assert.DoesNotContain("TenantDeletionRecords", scoped.Select(t => t.Name));

        var order = TenantDeletionService.DeleteOrder(db.Model, scoped).Select(t => t.Name).ToList();
        Assert.Equal(scoped.Count, order.Count);
        // Children come before their required parents.
        Assert.True(order.IndexOf("Reservations") < order.IndexOf("Rooms"));
        Assert.True(order.IndexOf("RoomTranslations") < order.IndexOf("Rooms"));
        foreach (var type in db.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") != null))
        foreach (var fk in type.GetForeignKeys().Where(f => f.PrincipalEntityType.FindProperty("TenantId") != null
                     && f.PrincipalEntityType != type && f.Properties.All(p => !p.IsNullable)))
            Assert.True(order.IndexOf(type.GetTableName()!) < order.IndexOf(fk.PrincipalEntityType.GetTableName()!),
                $"{type.GetTableName()} must be deleted before {fk.PrincipalEntityType.GetTableName()}");
    }

    // ---- Type (Demo / Live) rules ----

    [Fact]
    public async Task New_and_existing_hotels_are_Live_and_kind_changes_follow_the_rules()
    {
        await using var db = InMemory();
        var catalog = new TenantCatalogService(db);
        var hotel = await catalog.CreateAsync("otel-k", "Otel K");
        Assert.Equal(TenantKind.Live, hotel.Kind);
        var demo = await catalog.CreateAsync("otel-d", "Otel D", default, TenantKind.Demo);
        Assert.Equal(TenantKind.Demo, demo.Kind);
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.CreateAsync("otel-x", "X", default, (TenantKind)7));

        // Live -> Demo: confirmation AND the exact short name.
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeKindAsync(hotel.Id, TenantKind.Demo, false, "otel-k"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeKindAsync(hotel.Id, TenantKind.Demo, true, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeKindAsync(hotel.Id, TenantKind.Demo, true, "OTEL-K"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeKindAsync(hotel.Id, TenantKind.Demo, true, "otel-d"));
        Assert.Equal(TenantKind.Live, (await db.Tenants.SingleAsync(t => t.Id == hotel.Id)).Kind);
        await catalog.ChangeKindAsync(hotel.Id, TenantKind.Demo, true, " otel-k ");
        Assert.Equal(TenantKind.Demo, (await db.Tenants.SingleAsync(t => t.Id == hotel.Id)).Kind);

        // Demo -> Live: confirmation only.
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeKindAsync(hotel.Id, TenantKind.Live, false, null));
        await catalog.ChangeKindAsync(hotel.Id, TenantKind.Live, true, null);
        Assert.Equal(TenantKind.Live, (await db.Tenants.SingleAsync(t => t.Id == hotel.Id)).Kind);
    }

    // ---- End to end on PostgreSQL with the production runtime role ----

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Demo_hotel_is_deleted_completely_while_live_hotels_shared_accounts_and_other_data_stay()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);

        // The new-hotel form has no default type: without it nothing is created.
        using (var noKind = await IsolatedSaasHost.PostAsync(platform, "/Platform/New", "/Platform/Create", new()
               { ["slug"] = "no-kind", ["name"] = "No Kind", ["ownerEmail"] = "nokind@example.test", ["ownerPassword"] = IsolatedSaasHost.Password }))
        {
            Assert.Equal(HttpStatusCode.Redirect, noKind.StatusCode);
            Assert.Equal("/Platform/New", noKind.Headers.Location?.OriginalString);
            var kept = await IsolatedSaasHost.PageAsync(platform, "/Platform/New");
            Assert.Contains("name=\"kind\"", kept);
            Assert.Contains("value=\"no-kind\"", kept);
        }

        // B: a Live hotel owned by the shared account (Prova sahibi + Defne Villa durumu).
        const string shared = "shared-owner@example.test";
        var live = await CreateHotelAsync(host, platform, "live-b", "live", shared, IsolatedSaasHost.Password);
        // A: a Demo hotel whose Owner is the same shared account, plus a staff account that belongs only to A
        //    and the platform owner as administrator.
        var demo = await CreateHotelAsync(host, platform, "demo-a", "demo", shared, null);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.CreateAsync(new ApplicationUser
                { UserName = "staff-a@example.test", Email = "staff-a@example.test", FullName = "Staff A", EmailConfirmed = true }, IsolatedSaasHost.Password)).Succeeded);
            var catalog = scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            await catalog.AddMembershipAsync(demo.Id, "staff-a@example.test", TenantRole.Staff);
            await catalog.AddMembershipAsync(demo.Id, IsolatedSaasHost.PlatformEmail, TenantRole.Administrator);
            // Platform ledger: A has a subscription (deleted with it); C has a collection (blocks deletion).
            var platformUser = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!.Id;
            var subscriptions = scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>();
            var today = DateOnly.FromDateTime(DateTime.Today);
            await subscriptions.UpdateAsync(demo.Id, new SubscriptionUpdate(today, today.AddMonths(1), 100m, SubscriptionState.Active, 0, "Demo"), platformUser);
        }
        var ledgerHotel = await CreateHotelAsync(host, platform, "ledger-c", "demo", "ledger-c@example.test", IsolatedSaasHost.Password, activate: false);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var platformUser = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!.Id;
            var today = DateOnly.FromDateTime(DateTime.Today);
            var subscriptions = scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>();
            await subscriptions.UpdateAsync(ledgerHotel.Id, new SubscriptionUpdate(today, today.AddMonths(1), 100m, SubscriptionState.Active, 0, "Demo"), platformUser);
            var revision = (await subscriptions.GetAsync(ledgerHotel.Id))!.Revision;
            await scope.ServiceProvider.GetRequiredService<PlatformBillingService>().CollectAsync(ledgerHotel.Id,
                new PlatformCollectionInput(Guid.NewGuid(), revision, today, 100m, "TRY", PlatformCollectionMethod.BankTransfer, "Demo"), platformUser);
        }

        // A guest reservation in A gives rows in the reservation/guest/payment tables.
        await BookAsync(host, demo);
        // Files: one per hotel under the hotel's own upload folder.
        var demoFile = WriteUpload(host, demo.Id, "rooms", "a.jpg");
        var liveFile = WriteUpload(host, live.Id, "rooms", "b.jpg");

        var liveBefore = await CountsAsync(host, live.Id);
        var demoBefore = await CountsAsync(host, demo.Id);
        Assert.True(demoBefore.Values.Sum() > 20, "the demo hotel must have real data in many tables");
        Assert.Contains(demoBefore, c => c.Key == "Reservations" && c.Value > 0);
        Assert.Contains(demoBefore, c => c.Key == "TenantIntegrationCredentials" || c.Key == "SiteSettings");

        // ---- Live hotel: no delete button, no delete screen, POST refused ----
        var liveDetail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{live.Id}"));
        Assert.Contains("Canlı", liveDetail);
        Assert.DoesNotContain($"/Platform/{live.Id}/Delete", liveDetail);
        using (var screen = await platform.GetAsync($"/Platform/{live.Id}/Delete"))
            Assert.Equal(HttpStatusCode.Redirect, screen.StatusCode);
        using (var post = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{live.Id}", $"/Platform/{live.Id}/Delete",
                   new() { ["confirmSlug"] = "live-b", ["confirmDelete"] = "true" }))
            Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal(liveBefore, await CountsAsync(host, live.Id));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Services.TenantDeletionService>();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.DeleteAsync(live.Id, "live-b", true, "actor", "actor"));
            Assert.Contains("Canlı", error.Message);
        }

        // ---- Demo hotel, still active: preconditions listed, POST refused ----
        var demoDetail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}"));
        Assert.Contains($"/Platform/{demo.Id}/Delete", demoDetail);
        var activeScreen = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}/Delete"));
        Assert.Contains("id=\"blockers\"", activeScreen);
        Assert.Contains("askıya alın", activeScreen);
        await AssertRefusedAsync(platform, demo, "demo-a", "askıya alın");

        // Suspended but a remote Channex webhook is still recorded: refused with the Channex reason.
        await PlatformPostAsync(platform, demo.Id, "Active", new() { ["active"] = "false" });
        await SetRemoteWebhookAsync(host, demo.Id, "11111111-2222-3333-4444-555555555555");
        await AssertRefusedAsync(platform, demo, "demo-a", "webhook");
        // The remote key is dead (e.g. 401), so the operator deletes the webhook in the Channex panel by hand and marks it
        // here. Unconfirmed is refused; confirmed clears only the local record and lifts the webhook precondition.
        Assert.Contains("id=\"channexRemoteDeleted\"", await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}"));
        using (var unconfirmedRemote = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{demo.Id}",
                   $"/Platform/{demo.Id}/Channex/RemoteDeleted", new()))
            Assert.Equal(HttpStatusCode.Redirect, unconfirmedRemote.StatusCode);
        Assert.Contains("doğruladığınızı onaylayın", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}")));
        Assert.NotNull(await RemoteWebhookAsync(host, demo.Id));
        await PlatformPostAsync(platform, demo.Id, "Channex/RemoteDeleted", new() { ["confirmRemoteDeleted"] = "true" });
        Assert.Null(await RemoteWebhookAsync(host, demo.Id));
        Assert.DoesNotContain("id=\"channexRemoteDeleted\"", await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}"));
        Assert.DoesNotContain("webhook kaydı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}/Delete")));

        // Platform Channex POSTs above are audited into the hotel's own integration store (K1), so take a fresh
        // snapshot: only those audit rows were added, and the refused deletes below must change nothing.
        var demoAfterChannex = await CountsAsync(host, demo.Id);
        Assert.All(demoAfterChannex.Where(c => c.Key != "TenantIntegrationCredentials"),
            c => Assert.Equal(demoBefore[c.Key], c.Value));
        Assert.True(demoAfterChannex["TenantIntegrationCredentials"] > demoBefore["TenantIntegrationCredentials"]);
        demoBefore = demoAfterChannex;

        // Wrong short name and missing confirmation are refused.
        await AssertRefusedAsync(platform, demo, "Demo-A", "birebir");
        using (var unconfirmed = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{demo.Id}/Delete", $"/Platform/{demo.Id}/Delete",
                   new() { ["confirmSlug"] = "demo-a" }))
            Assert.Equal(HttpStatusCode.OK, unconfirmed.StatusCode);
        Assert.Equal(demoBefore, await CountsAsync(host, demo.Id));

        // The hotel with a platform collection is never deleted (ledger policy).
        var ledgerScreen = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{ledgerHotel.Id}/Delete"));
        Assert.Contains("tahsilat kaydı", ledgerScreen);
        await AssertRefusedAsync(platform, ledgerHotel, "ledger-c", "tahsilat");

        // ---- Confirmation screen shows the counts; then the real delete ----
        var screenReady = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{demo.Id}/Delete"));
        Assert.DoesNotContain("id=\"blockers\"", screenReady);
        Assert.Contains("Rezervasyon", screenReady);
        Assert.Contains("yedek", screenReady);
        using (var deleted = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{demo.Id}/Delete", $"/Platform/{demo.Id}/Delete",
                   new() { ["confirmSlug"] = "demo-a", ["confirmDelete"] = "true" }))
        {
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
            Assert.Equal("/Platform", deleted.Headers.Location!.OriginalString);
        }

        // Nothing of A is left in any physical TenantId table; B is untouched.
        Assert.All(await CountsAsync(host, demo.Id), c => Assert.Equal(0, c.Value));
        Assert.Equal(liveBefore, await CountsAsync(host, live.Id));
        Assert.False(File.Exists(demoFile));
        Assert.False(Directory.Exists(Path.Combine(host.UploadsPath, "tenants", demo.Id.ToString("N"))));
        Assert.True(File.Exists(liveFile));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.False(await db.Tenants.AnyAsync(t => t.Id == demo.Id));
            Assert.False(await db.TenantSubscriptions.AnyAsync(s => s.HotelId == demo.Id));
            Assert.False(await db.TenantSubscriptionChanges.AnyAsync(s => s.HotelId == demo.Id));
            Assert.True(await db.PlatformCollections.AnyAsync(c => c.HotelId == ledgerHotel.Id));
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            // Account that belonged only to A: deleted. Shared Owner: kept with its B membership and password.
            Assert.Null(await users.FindByEmailAsync("staff-a@example.test"));
            var sharedUser = await users.FindByEmailAsync(shared);
            Assert.NotNull(sharedUser);
            Assert.True(await users.CheckPasswordAsync(sharedUser!, IsolatedSaasHost.Password));
            Assert.True(await db.TenantMemberships.AnyAsync(m => m.UserId == sharedUser!.Id && m.TenantId == live.Id && m.Role == TenantRole.Owner));
            Assert.False(await db.TenantMemberships.AnyAsync(m => m.TenantId == demo.Id));
            // The platform owner account is never deleted.
            Assert.NotNull(await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail));

            // Platform-level audit: who, when, which hotel, counts only.
            var record = await db.TenantDeletionRecords.SingleAsync();
            Assert.Equal(demo.Id, record.DeletedTenantId);
            Assert.Equal("demo-a", record.Slug);
            Assert.Equal(TenantKind.Demo, record.Kind);
            Assert.Equal(IsolatedSaasHost.PlatformEmail, record.ActorName);
            Assert.Equal(1, record.FileCount);
            Assert.Equal(1, record.AccountsDeleted);
            Assert.Equal(2, record.AccountsKept);
            var counts = JsonSerializer.Deserialize<Dictionary<string, int>>(record.TableCountsJson)!;
            Assert.Equal(demoBefore["Reservations"], counts["Reservations"]);
            Assert.Equal(1, counts["Tenants"]);
            Assert.DoesNotContain(shared, record.TableCountsJson + record.Name + record.Slug);
            Assert.DoesNotContain("staff-a", record.TableCountsJson + record.Name + record.Slug);
        }

        // The address answers 404 and the hotel is gone from the platform list; the short name can be reused.
        using (var guest = host.Client(demo.Host))
            Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync("/")).StatusCode);
        var list = await IsolatedSaasHost.PageAsync(platform, "/Platform");
        Assert.Contains("Demo oteli silindi", WebUtility.HtmlDecode(list));
        Assert.DoesNotContain($"href=\"/Platform/{demo.Id}\"", list);
        Assert.DoesNotContain($"href=\"/Platform/{demo.Id}\"", await IsolatedSaasHost.PageAsync(platform, "/Platform?kind=demo"));
        using (var again = await IsolatedSaasHost.PostAsync(platform, "/Platform/New", "/Platform/Create", new()
               { ["slug"] = "demo-a", ["name"] = "Demo A again", ["ownerEmail"] = "again@example.test", ["ownerPassword"] = IsolatedSaasHost.Password, ["kind"] = "demo" }))
            Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
    }

    private sealed record Hotel(Guid Id, string Slug, string Host, string OwnerEmail);

    private static async Task<Hotel> CreateHotelAsync(IsolatedSaasHost host, HttpClient platform, string slug, string kind,
        string ownerEmail, string? password, bool activate = true)
    {
        var form = new Dictionary<string, string>
            { ["slug"] = slug, ["name"] = "Synthetic " + slug, ["ownerEmail"] = ownerEmail, ["ownerFullName"] = "Synthetic Owner", ["kind"] = kind };
        if (password != null) form["ownerPassword"] = password;
        else { form["linkExisting"] = "true"; form["confirmedEmail"] = ownerEmail; }
        using (var create = await IsolatedSaasHost.PostAsync(platform, "/Platform/New", "/Platform/Create", form))
            Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        Guid id;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var tenant = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.SingleAsync(t => t.Slug == slug);
            Assert.Equal(kind == "demo" ? TenantKind.Demo : TenantKind.Live, tenant.Kind);
            id = tenant.Id;
        }
        var domainHost = slug + ".localhost";
        if (!activate) return new(id, slug, domainHost, ownerEmail);
        await PlatformPostAsync(platform, id, "Address", new() { ["host"] = domainHost });
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var domain = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantDomains.SingleAsync(d => d.TenantId == id);
            await PlatformPostAsync(platform, id, "VerifyDomain", new() { ["domainId"] = domain.Id.ToString() });
        }
        await PlatformPostAsync(platform, id, "Active", new() { ["active"] = "true" });
        using var client = host.Client(domainHost);
        await IsolatedSaasHost.LoginAsync(client, ownerEmail);
        using var setup = await SetupWizardDriver.CompleteAsync(client, new SetupWizardDriver.Options
        {
            BusinessName = "Synthetic " + slug, ContactEmail = ownerEmail, CodePrefix = slug[..1].ToUpperInvariant(),
            FirstNumber = 1, BasePrice = 1000, FinishMode = "publish"
        });
        Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
        return new(id, slug, domainHost, ownerEmail);
    }

    private static async Task BookAsync(IsolatedSaasHost host, Hotel hotel)
    {
        int roomId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            roomId = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Rooms.FirstAsync()).Id;
        }
        using var guest = host.Client(hotel.Host);
        var form = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        using var reservation = await guest.PostAsync("/Reservation/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = IsolatedSaasHost.Input(form, "__RequestVerificationToken"),
            ["RoomId"] = roomId.ToString(), ["CheckInDate"] = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd"),
            ["CheckOutDate"] = DateTime.Today.AddDays(32).ToString("yyyy-MM-dd"), ["GuestName"] = "Synthetic Guest",
            ["GuestPhone"] = "5550000000", ["GuestEmail"] = "guest@example.test", ["GuestCount"] = "2",
            ["PaymentMethod"] = "BankTransfer", ["AcceptTerms"] = "true",
            ["TermsVersion"] = IsolatedSaasHost.Input(form, "TermsVersion"), ["ExpectedTotal"] = "2000",
            ["ClientRequestId"] = Guid.NewGuid().ToString("N")
        }));
        Assert.Equal(HttpStatusCode.OK, reservation.StatusCode);
        using var result = JsonDocument.Parse(await reservation.Content.ReadAsStringAsync());
        Assert.True(result.RootElement.GetProperty("success").GetBoolean(), result.RootElement.ToString());
    }

    private static string WriteUpload(IsolatedSaasHost host, Guid tenantId, string folder, string name)
    {
        var directory = Path.Combine(host.UploadsPath, "tenants", tenantId.ToString("N"), folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);
        return path;
    }

    // Rows per physical table that has a TenantId column (from the live schema, not the EF model).
    private static async Task<Dictionary<string, int>> CountsAsync(IsolatedSaasHost host, Guid tenantId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tables = await db.Database.SqlQueryRaw<string>("""
            SELECT c.table_name AS "Value" FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema=c.table_schema AND t.table_name=c.table_name
            WHERE c.table_schema='public' AND c.column_name='TenantId' AND t.table_type='BASE TABLE'
            """).ToListAsync();
        // The physical schema and the model-derived delete scope are the same set.
        Assert.Equal(tables.Order(StringComparer.Ordinal), TenantDeletionService.ScopedTables(db.Model).Select(t => t.Name));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var table in tables.Order(StringComparer.Ordinal))
        {
            // Schema-discovered identifiers must be quoted; the hotel is always passed as a parameter.
            var quotedTable = "\"" + table.Replace("\"", "\"\"") + "\"";
            var countSql = $"SELECT count(*)::int AS \"Value\" FROM public.{quotedTable} WHERE \"TenantId\" = {{0}}";
            counts[table] = await db.Database.SqlQueryRaw<int>(countSql, tenantId).SingleAsync();
        }
        return counts;
    }

    private static async Task AssertRefusedAsync(HttpClient platform, Hotel hotel, string typedSlug, string reason)
    {
        using var response = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{hotel.Id}/Delete", $"/Platform/{hotel.Id}/Delete",
            new() { ["confirmSlug"] = typedSlug, ["confirmDelete"] = "true" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(reason, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private static async Task SetRemoteWebhookAsync(IsolatedSaasHost host, Guid tenantId, string? externalId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        tenant.ChannexWebhookExternalId = externalId;
        await db.SaveChangesAsync();
    }

    private static async Task<string?> RemoteWebhookAsync(IsolatedSaasHost host, Guid tenantId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId).Select(t => t.ChannexWebhookExternalId).SingleAsync();
    }

    private static async Task PlatformPostAsync(HttpClient platform, Guid id, string action, Dictionary<string, string> form)
    {
        var detail = $"/Platform/{id}";
        using var response = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/" + action, form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("alert err", await IsolatedSaasHost.PageAsync(platform, detail));
    }
}

extern alias WebHost;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using ImageMagick;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using IntegrationStore = WebHost::IVA.HotelManagement.Web.Services.TenantIntegrationStore;

namespace IVA.HotelManagement.Tests;

// Acceptance of the real HTTP pipeline, with new synthetic tenants and no external service traffic.
// Complements the service/middleware tests; does not certify provider sandbox/OTA behavior or capacity.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private sealed record Hotel(Guid Id, string Host, string Email, string OwnerId, int Room);
    private static readonly DateTime Day = DateTime.Today.AddDays(40);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OriginalMediaVariantsAndWarmCalendarCachesStayOnTheirHost()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "resources-a");
        var b = await HotelAsync(host, "resources-b");
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        var photos = new Dictionary<Guid, string>();
        foreach (var hotel in new[] { a, b })
        {
            var folder = Path.Combine(host.UploadsPath, "tenants", hotel.Id.ToString("N"), "rooms");
            Directory.CreateDirectory(folder);
            using var image = new MagickImage(hotel == a ? MagickColors.Blue : MagickColors.Red, 640, 480);
            image.Write(Path.Combine(folder, "same-name.png"), MagickFormat.Png);
            photos[hotel.Id] = $"/uploads/tenants/{hotel.Id:N}/rooms/same-name.png";
        }
        byte[]? firstVariant = null;
        foreach (var (hotel, own, foreign) in new[] { (a, ca, cb), (b, cb, ca) })
        {
            var photo = photos[hotel.Id];
            using var original = await own.GetAsync(photo);
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal("image/png", original.Content.Headers.ContentType!.MediaType);
            var physical = Path.Combine(host.UploadsPath, photo["/uploads/".Length..].Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(await File.ReadAllBytesAsync(physical), await original.Content.ReadAsByteArrayAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(photo)).StatusCode);
            var url = $"/media/image?path={Uri.EscapeDataString(photo)}&width=240&height=180";
            using var variant = await own.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, variant.StatusCode);
            Assert.Equal("image/webp", variant.Content.Headers.ContentType!.MediaType);
            Assert.True(variant.Headers.CacheControl!.Public);
            var bytes = await variant.Content.ReadAsByteArrayAsync();
            using (var decoded = new MagickImage(bytes))
            { Assert.Equal(240u, decoded.Width); Assert.Equal(180u, decoded.Height); }
            if (firstVariant == null) firstVariant = bytes;
            else Assert.False(firstVariant.SequenceEqual(bytes));
            Assert.Equal(bytes, await own.GetByteArrayAsync(url)); // warm variant
            Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await own.GetAsync(url.Replace("width=240", "width=241"))).StatusCode);
            // Private derivative cache must not become a static download path, even on the owning host.
            foreach (var file in Directory.GetFiles(Path.Combine(host.UploadsPath, ".variants"), "*.webp", SearchOption.AllDirectories))
            {
                var direct = "/uploads/" + Path.GetRelativePath(host.UploadsPath, file).Replace('\\', '/');
                Assert.Equal(HttpStatusCode.NotFound, (await own.GetAsync(direct)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(direct)).StatusCode);
            }
        }
        Directory.CreateDirectory(Path.Combine(host.UploadsPath, "site"));
        await File.WriteAllTextAsync(Path.Combine(host.UploadsPath, "site", "legacy.txt"), "synthetic legacy");
        Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync("/uploads/site/legacy.txt")).StatusCode);
        using var unknown = host.Client("unknown.localhost");
        Assert.Equal(HttpStatusCode.NotFound, (await unknown.GetAsync(photos[a.Id])).StatusCode);
        foreach (var path in new[] { $"/uploads/tenants/{a.Id:N}/rooms/%252e%252e/same-name.png", "/uploads/.variants/missing.webp" })
            Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync(path)).StatusCode);

        var gridUrl = $"/Reservation/AvailabilityGrid?from={Day:yyyy-MM-dd}&days=2";
        var gridA = await JsonAsync(ca, gridUrl);
        var gridB = await JsonAsync(cb, gridUrl);
        AssertGrid(gridA, a.Room, "available");
        AssertGrid(gridB, b.Room, "available");
        var calendarA = $"/Room/Availability?roomId={a.Room}&year={Day.Year}&month={Day.Month}";
        Assert.Equal("Synthetic resources-a", (await JsonAsync(ca, calendarA)).GetProperty("roomName").GetString());
        var foreignCalendar = await JsonAsync(cb, calendarA);
        Assert.Equal("", foreignCalendar.GetProperty("roomName").GetString());
        Assert.Empty(foreignCalendar.GetProperty("days").EnumerateArray());
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        using (var block = await IsolatedSaasHost.PostAsync(ca, "/Admin/Calendar", "/Admin/Calendar/BlockDate",
            new() { ["roomId"] = a.Room.ToString(), ["date"] = Day.ToString("yyyy-MM-dd") }))
            await AssertSuccessAsync(block, true);
        AssertGrid(await JsonAsync(ca, gridUrl), a.Room, "closed");
        Assert.Equal(gridB.GetRawText(), (await JsonAsync(cb, gridUrl)).GetRawText());
        using (var denied = await IsolatedSaasHost.PostAsync(ca, "/Admin/Calendar", "/Admin/Calendar/BlockDate",
            new() { ["roomId"] = b.Room.ToString(), ["date"] = Day.ToString("yyyy-MM-dd") }))
            await AssertSuccessAsync(denied, false);
        AssertGrid(await JsonAsync(cb, gridUrl), b.Room, "available");
        await EvidenceAsync("resources", new { tenants = 2, originalAndVariantHostIsolation = true,
            privateVariantCacheDenied = true, warmCalendarIsolation = true, ownHttpMutationInvalidatesCache = true,
            foreignHttpMutationRejected = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CookiesRoleChangesAndMembershipRevocationAreEnforcedOnEveryHttpRequest()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "roles-a");
        var b = await HotelAsync(host, "roles-b");
        // The same global user legitimately belongs to both hotels; a cookie is still bound to one tenant.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TenantMemberships.Add(new() { TenantId = b.Id, UserId = a.OwnerId, Role = TenantRole.Administrator });
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            Assert.True((await roles.CreateAsync(new IdentityRole("Admin"))).Succeeded);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.AddToRoleAsync((await users.FindByIdAsync(a.OwnerId))!, "Admin")).Succeeded);
            await db.SaveChangesAsync();
        }
        var cookies = new CookieContainer();
        using var ca = host.Client(a.Host, cookies);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.PageAsync(ca, "/Admin/Personnel");
        var originalCookie = cookies.GetCookieHeader(ca.BaseAddress!);
        Assert.Contains("IVA.Tenant.Identity=", originalCookie);
        using (var copied = new HttpRequestMessage(HttpMethod.Get, "/Admin/Dashboard"))
        {
            copied.Headers.Add("Cookie", originalCookie);
            using var rejected = await cb.SendAsync(copied);
            AssertLoginChallenge(rejected);
        }
        await IsolatedSaasHost.LoginAsync(cb, a.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync("/Admin/Personnel")).StatusCode); // Owner-only.
        await IsolatedSaasHost.PageAsync(cb, $"/Admin/RoomManagement/Edit/{b.Room}");
        Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync("/Platform")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync($"/Admin/RoomManagement/Edit/{b.Room}")).StatusCode);

        await MembershipAndLoginAsync(host, a, ca, TenantRole.Staff);
        await IsolatedSaasHost.PageAsync(ca, "/Admin/Dashboard");
        Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync("/Admin/Personnel")).StatusCode);
        using (var denied = await IsolatedSaasHost.PostAsync(ca, "/Admin/Calendar", "/Admin/Calendar/BlockDate",
            new() { ["roomId"] = a.Room.ToString(), ["date"] = Day.ToString("yyyy-MM-dd") }))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        await IsolatedSaasHost.PageAsync(cb, $"/Admin/RoomManagement/Edit/{b.Room}"); // B's Administrator role survives A's downgrade.
        await MembershipAsync(host, a, TenantRole.Staff, false);
        using (var revoked = await ca.GetAsync("/Admin/Dashboard")) AssertLoginChallenge(revoked);
        await IsolatedSaasHost.PageAsync(cb, $"/Admin/RoomManagement/Edit/{b.Room}");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Empty(await db.BlockedDates.IgnoreQueryFilters().ToListAsync());
            Assert.True(await db.UserRoles.AnyAsync(r => r.UserId == a.OwnerId)); // Global Admin did not override Staff.
        }
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        await IsolatedSaasHost.PageAsync(platform, "/Platform");
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync("/Admin/Dashboard")).StatusCode);
        await EvidenceAsync("sessions", new { tenants = 2, multiMembershipCookieReplayRejected = true,
            globalAdminCannotBypassTenantRole = true, liveRoleDowngradeEnforced = true, revocationEnforced = true,
            otherMembershipPreserved = true, platformBoundaryEnforced = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AnonymousPaymentCallbacksBindHostTokenAndBasketAndCreditExactlyOnce()
    {
        var probe = new PaymentProbe();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: services =>
        {
            services.RemoveAll<IPaymentServiceFactory>();
            services.AddScoped<IPaymentServiceFactory>(sp => new SyntheticProvider(sp.GetRequiredService<ITenantContext>(), probe));
        });
        var a = await HotelAsync(host, "payment-a");
        var b = await HotelAsync(host, "payment-b");
        foreach (var hotel in new[] { a, b })
        {
            await using var scope = host.Services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var booking = new Reservation { RoomId = hotel.Room, GuestName = "Synthetic payer", GuestCount = 1,
                TotalPrice = 100, CheckInDate = Day, CheckOutDate = Day.AddDays(1) };
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            probe.Bindings[hotel.Id] = token;
            db.Payments.Add(new Payment { Reservation = booking, Provider = "Iyzico", ConversationId = "same-basket",
                Amount = 100, CheckoutTokenHash = PaymentVerification.HashToken(token) });
            await db.SaveChangesAsync();
        }
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        using var unknown = host.Client("unknown.localhost");
        var callback = "/Reservation/PaymentCallback?cid=same-basket&lang=//evil.example&tenantId=" + a.Id;
        async Task<HttpResponseMessage> Send(HttpClient client, string token) =>
            await client.PostAsync(callback, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }));
        using (var rejected = await Send(cb, probe.Bindings[a.Id])) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using (var rejected = await Send(ca, probe.Bindings[b.Id])) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using (var rejected = await Send(unknown, probe.Bindings[a.Id])) Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        Assert.Empty(probe.Calls);
        await AssertPaymentsAsync(host, a, "Pending", 0);
        await AssertPaymentsAsync(host, b, "Pending", 0);
        // No browser login/CSRF: the stored token binding and fake server retrieval authenticate the callback.
        var firstPair = await Task.WhenAll(Send(ca, probe.Bindings[a.Id]), Send(ca, probe.Bindings[a.Id]));
        foreach (var response in firstPair)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                var location = response.Headers.Location!.OriginalString;
                Assert.StartsWith("/tr/Reservation/Confirmation/", location);
                Assert.Contains("?t=", location);
                Assert.DoesNotContain("evil", location);
                // Existing TR canonicalization preserves the token while removing the language prefix.
                using var canonical = await ca.GetAsync(location);
                Assert.Equal(HttpStatusCode.MovedPermanently, canonical.StatusCode);
                var target = canonical.Headers.Location!.OriginalString;
                Assert.Equal(location[3..], target);
                using var confirmation = await ca.GetAsync(target);
                Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
                Assert.True(confirmation.Headers.CacheControl!.NoStore);
                Assert.Equal("no-referrer", Assert.Single(confirmation.Headers.GetValues("Referrer-Policy")));
                Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync(target)).StatusCode);
                using var noToken = await ca.GetAsync(target.Split('?')[0]);
                Assert.Equal(HttpStatusCode.NotFound, noToken.StatusCode);
            }
        }
        await AssertPaymentsAsync(host, a, "Success", 100);
        await AssertPaymentsAsync(host, b, "Pending", 0);
        var callsBeforeReplay = probe.Calls.Count;
        using (var replay = await Send(ca, probe.Bindings[a.Id])) Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.Equal(callsBeforeReplay, probe.Calls.Count);
        using (var valid = await Send(cb, probe.Bindings[b.Id])) Assert.Equal(HttpStatusCode.Redirect, valid.StatusCode);
        await AssertPaymentsAsync(host, b, "Success", 100);
        Assert.All(probe.Calls, id => Assert.Contains(id, new[] { a.Id, b.Id }));
        await EvidenceAsync("payments", new { tenants = 2, foreignTokenRejectedBeforeProvider = true,
            anonymousCallbackAccepted = true, concurrentAndSequentialReplaySingleCredit = true,
            eachTenantLedgerTotalTry = 100, eachTenantOutboxCount = 1, redirectAndGuestTokenIsolation = true,
            provider = "synthetic-in-process", sandboxAccepted = false });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task WebhookSecretsPropertiesAndActivationOnlyWakeTheCorrectTenant()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "webhook-a");
        var b = await HotelAsync(host, "webhook-b");
        var propertyA = Guid.NewGuid().ToString();
        var propertyB = Guid.NewGuid().ToString();
        var secretA = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var secretB = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await WebhookAsync(host, a, propertyA, secretA, true, true);
        await WebhookAsync(host, b, propertyB, secretB, true, true);
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        var queue = host.Services.GetRequiredService<ChannexWebhookQueue>();
        async Task Expect(HttpClient client, string? secret, string property, HttpStatusCode status, string eventName = "booking_new")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/channex/webhook")
            { Content = JsonContent.Create(new { @event = eventName, property_id = property }) };
            if (secret != null) request.Headers.Add("X-Channex-Webhook-Secret", secret);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.DoesNotContain(secretA, await response.Content.ReadAsStringAsync());
        }
        await Expect(ca, null, propertyA, HttpStatusCode.Unauthorized);
        await Expect(cb, secretA, propertyB, HttpStatusCode.Unauthorized);
        await Expect(ca, secretA, propertyB, HttpStatusCode.NotFound);
        Assert.Equal(0, queue.PendingCount);
        // Correct secret/property still need the platform switch and module, on the registered callback host.
        await WebhookAsync(host, a, propertyA, secretA, false, true);
        await Expect(ca, secretA, propertyA, HttpStatusCode.NotFound);
        await WebhookAsync(host, a, propertyA, secretA, true, false);
        await Expect(ca, secretA, propertyA, HttpStatusCode.NotFound);
        await WebhookAsync(host, a, propertyA, secretA, true, true, callbackHost: b.Host);
        await Expect(ca, secretA, propertyA, HttpStatusCode.NotFound);
        await WebhookAsync(host, a, propertyA, secretA, true, true);
        await Expect(ca, secretA, propertyA, HttpStatusCode.BadRequest, "");
        await Expect(ca, secretA, propertyA, HttpStatusCode.Accepted, "unknown_event");
        Assert.Equal(0, queue.PendingCount);
        await Expect(ca, secretA, propertyA, HttpStatusCode.Accepted);
        await Expect(ca, secretA, propertyA, HttpStatusCode.Accepted); // coalesced repeat
        Assert.Equal(1, queue.PendingCount);
        Assert.False(queue.TryEnqueue(a.Id));
        Assert.True(queue.TryEnqueue(b.Id)); // A did not wake B.
        Assert.Equal(2, queue.PendingCount);
        // A valid B webhook is also a coalesced no-op in B's existing slot.
        await Expect(cb, secretB, propertyB, HttpStatusCode.Accepted);
        Assert.Equal(2, queue.PendingCount);
        foreach (var hotel in new[] { a, b })
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Empty(await db.Reservations.ToListAsync());
            Assert.Empty(await db.Payments.ToListAsync());
            Assert.Empty(await db.ChannelBookingRevisions.ToListAsync());
        }
        await EvidenceAsync("webhooks", new { tenants = 2, secretAndPropertyHostIsolation = true,
            platformActivationAndModuleRequired = true, duplicateWakeupsCoalesced = true,
            envelopeDoesNotWriteBookings = true, externalFeedProcessingTested = false, realOtaAccepted = false });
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
        var room = new Room { Name = "Synthetic " + slug, RoomCode = "101", IsActive = true,
            Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var owner = await db.TenantMemberships.SingleAsync(m => m.TenantId == result.Tenant.Id);
        return new(result.Tenant.Id, domain.Host, slug + "@example.test", owner.UserId, room.Id);
    }

    private static async Task MembershipAsync(IsolatedSaasHost host, Hotel hotel, TenantRole role, bool active)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var member = await db.TenantMemberships.SingleAsync(m => m.TenantId == hotel.Id && m.UserId == hotel.OwnerId);
        member.Role = role; member.IsActive = active;
        await db.SaveChangesAsync();
    }

    // A role transition now rejects the previous ticket before fresh role-specific UI assertions.
    // Preserve both checks: first old-session invalidation, then the new role's actual permissions.
    private static async Task MembershipAndLoginAsync(IsolatedSaasHost host, Hotel hotel, HttpClient client, TenantRole role)
    {
        await MembershipAsync(host, hotel, role, true);
        using (var old = await client.GetAsync("/Admin/Calendar")) AssertLoginChallenge(old);
        await IsolatedSaasHost.LoginAsync(client, hotel.Email);
    }

    private static void AssertLoginChallenge(HttpResponseMessage response)
    { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Contains("/Admin/Login", response.Headers.Location!.OriginalString); }

    private static async Task<JsonElement> JsonAsync(HttpClient client, string path)
    {
        using var result = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private static void AssertGrid(JsonElement json, int roomId, string status)
    {
        var room = Assert.Single(json.GetProperty("rooms").EnumerateArray());
        Assert.Equal(roomId, room.GetProperty("id").GetInt32());
        Assert.Equal(status, room.GetProperty("nights")[0].GetProperty("status").GetString());
        Assert.DoesNotContain("guestName", json.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reservationId", json.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task AssertSuccessAsync(HttpResponseMessage response, bool expected)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expected, json.RootElement.GetProperty("success").GetBoolean());
    }

    private static async Task AssertPaymentsAsync(IsolatedSaasHost host, Hotel hotel, string status, decimal paid)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(status, (await db.Payments.SingleAsync()).Status);
        Assert.Equal(paid, (await db.Reservations.SingleAsync()).PaidAmount);
        Assert.Equal(paid == 0 ? 0 : 1, await db.PaymentEntries.CountAsync());
        Assert.Equal(paid, await db.PaymentEntries.SumAsync(e => e.Amount));
        Assert.Equal(paid == 0 ? 0 : 1, await db.NotificationOutbox.CountAsync());
    }

    private static async Task WebhookAsync(IsolatedSaasHost host, Hotel hotel, string property, string secret,
        bool active, bool module, string? callbackHost = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == hotel.Id);
        // Synthetic local activation fixture only. No platform/provider registration action is invoked.
        tenant.AllowedModulesJson = JsonSerializer.Serialize(module ? new[] { ModuleKeys.ChannelChannex } : Array.Empty<string>());
        tenant.ChannexWebhookEnabled = active;
        tenant.ChannexWebhookPropertyId = property;
        tenant.ChannexWebhookCallbackUrl = $"https://{callbackHost ?? hotel.Host}/api/channex/webhook";
        await db.SaveChangesAsync();
        await sp.GetRequiredService<IntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
        { Enabled = true, ApiKey = "synthetic-unused", PropertyId = property, WebhookSecret = secret });
    }

    private static async Task EvidenceAsync(string name, object acceptance)
    {
        var folder = Path.Combine(IsolatedSaasHost.FindRepository(), "tmp", "saas-readiness", "http-isolation");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new
        { format = "iva-saas-http-isolation-v1", measuredAtUtc = DateTime.UtcNow, acceptance,
            database = "fresh disposable local PostgreSQL", realHttp = true, syntheticDataOnly = true,
            productionAccepted = false, deployed = false }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class PaymentProbe
    {
        public ConcurrentDictionary<Guid, string> Bindings { get; } = new();
        public ConcurrentBag<Guid> Calls { get; } = new();
    }

    private sealed class SyntheticProvider(ITenantContext tenant, PaymentProbe probe) : IPaymentServiceFactory, IPaymentService
    {
        public string ProviderName => "Iyzico";
        public IPaymentService GetActiveProvider() => this;
        public Task<PaymentResultDto> VerifyAsync(string token)
        {
            var id = tenant.Tenant.Id;
            Assert.True(probe.Bindings[id] == token, "Provider must receive only its tenant's bound token.");
            probe.Calls.Add(id);
            return Task.FromResult(new PaymentResultDto { Success = true, SignatureVerified = true, Token = token,
                BasketId = "same-basket", Currency = "TRY", BasketAmount = 100, PaidAmount = 100,
                ProviderTransactionId = "same-provider-transaction" });
        }
        public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request) => throw new NotSupportedException();
        public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request) => throw new NotSupportedException();
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) => throw new NotSupportedException();
    }
}

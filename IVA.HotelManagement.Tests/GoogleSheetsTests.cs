using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.GoogleSheets;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class GoogleSheetsTests
{
    internal static string AccountJson(string email = "synthetic@sheet-test.iam.gserviceaccount.com", bool legacyPem = false)
    {
        using var key = RSA.Create(2048);
        return JsonSerializer.Serialize(new { type = "service_account", client_email = email,
            private_key = legacyPem ? key.ExportRSAPrivateKeyPem() : key.ExportPkcs8PrivateKeyPem(), token_uri = "https://untrusted.example.test/token", private_key_id = "synthetic-not-a-real-key" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OAuth_uses_typed_service_account_and_fixed_endpoint_ignoring_json_token_uri(bool legacyPem)
    {
        var wire = new OAuthWire();
        var source = new GoogleSheetsTokenSource(new GoogleSheetsOAuthFactory(() => wire));
        var token = await source.TokenAsync(TenantGoogleSheetsCredentialStore.Parse(AccountJson(legacyPem: legacyPem)), CancellationToken.None);
        Assert.Equal("synthetic-oauth-token", token);
        Assert.Equal("https://oauth2.googleapis.com/token", Assert.Single(wire.Uris).AbsoluteUri);
        Assert.Contains("grant_type=urn", wire.Body);
        Assert.DoesNotContain("PRIVATE", wire.Body);
    }

    [Fact]
    public async Task Credentials_validate_encrypt_replace_delete_and_do_not_cross_hotels()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        await using var db = new ApplicationDbContext(options, new TenantScope(a));
        await using var other = new ApplicationDbContext(options, new TenantScope(b));
        var protection = new EphemeralDataProtectionProvider();
        var store = new TenantGoogleSheetsCredentialStore(db, new TenantSensitiveDataProtector(db, protection));
        var foreign = new TenantGoogleSheetsCredentialStore(other, new TenantSensitiveDataProtector(other, protection));
        var json = AccountJson();
        foreach (var invalid in new[] { "{}", json.Replace("service_account", "authorized_user"), json.Replace("PRIVATE KEY", "PUBLIC KEY"), "not-json" })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(invalid));
            Assert.Equal(TenantGoogleSheetsCredentialStore.Invalid, error.Message);
            Assert.Empty(await db.TenantIntegrationCredentials.ToListAsync());
        }
        await store.SaveAsync(json);
        Assert.True((await store.InfoAsync()).Saved);
        var encrypted = (await db.TenantIntegrationCredentials.SingleAsync()).ProtectedPayload;
        Assert.DoesNotContain("PRIVATE KEY", encrypted);
        Assert.Null(await foreign.ReadAsync());
        other.TenantIntegrationCredentials.Add(new() { Section = TenantGoogleSheetsCredentialStore.Section, ProtectedPayload = encrypted });
        await other.SaveChangesAsync();
        Assert.Null(await foreign.ReadAsync()); // Kopyalanmış şifreli değer de başka otelde açılamaz.
        await store.SaveAsync(AccountJson("replacement@sheet-test.iam.gserviceaccount.com"));
        Assert.Equal("replacement@sheet-test.iam.gserviceaccount.com", (await store.InfoAsync()).Email);
        Assert.Single(await db.TenantIntegrationCredentials.ToListAsync());
        await store.RemoveAsync();
        Assert.Null(await store.ReadAsync());
    }

    [Fact]
    public async Task Source_cells_match_two_rooms_late_payment_placeholders_and_negative_expenses()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var id = Guid.NewGuid(); var scope = new TenantScope(id);
        await using var db = new ApplicationDbContext(options, scope);
        db.Tenants.Add(new Tenant { Id = id, Name = "Synthetic", Slug = "synthetic", IsActive = true });
        var rooms = new[] { new Room { RoomCode = "101", Name = "One", IsActive = true }, new Room { RoomCode = "102", Name = "Two", IsActive = true } };
        db.Rooms.AddRange(rooms);
        var category = new ExpenseCategory { Name = "Renamed source category" };
        db.ExpenseCategories.Add(category); await db.SaveChangesAsync();
        var day = TenantTimeZone.NowIn("Europe/Istanbul").Date;
        db.Reservations.Add(new Reservation { RoomId = rooms[0].Id, GuestName = "Synthetic guest", GuestCount = 2,
            CheckInDate = day.AddDays(-2), CheckOutDate = day, TotalPrice = 1001, PaidAmount = 601,
            Currency = "EUR", PaymentMethod = PaymentMethods.BankTransfer, Status = ReservationStatus.Confirmed, Notes = "Synthetic note" });
        db.Reservations.Add(new Reservation { RoomId = rooms[1].Id, GuestName = "Synthetic future", GuestCount = 1,
            CheckInDate = day, CheckOutDate = day.AddDays(1), TotalPrice = 50, Currency = "TL", Status = ReservationStatus.Confirmed });
        db.Expenses.AddRange(new Expense { ExpenseCategoryId = category.Id, Date = new DateTime(2025,12,31), Amount = 30, Description = "Excluded old" },
            new Expense { ExpenseCategoryId = category.Id, Date = day, Amount = -25, Description = "Synthetic negative" });
        await db.SaveChangesAsync();
        var settings = new Settings();
        settings.Values[GoogleSheetsSyncService.CategoryCodeKey(category.Id)] = "Bills";
        var credentials = new TenantGoogleSheetsCredentialStore(db, new TenantSensitiveDataProtector(db, new EphemeralDataProtectionProvider()));
        await credentials.SaveAsync(AccountJson());
        var fake = new FakeSheets(day);
        var sync = new GoogleSheetsSyncService(db, settings, credentials, fake, scope, NullLogger<GoogleSheetsSyncService>.Instance);
        var result = await sync.SyncNowAsync();
        Assert.Equal(GoogleSheetsSyncOutcome.Succeeded, result.Outcome);
        var occupied = fake.Written["101"][8];
        Assert.Equal(("Synthetic guest", "2 Kişi", "501", "301", "EUR", "BANKA HAVALESİ", "Synthetic note"),
            (occupied.GuestName, occupied.GuestCount, occupied.Price, occupied.Paid, occupied.Currency, occupied.PaymentMethod, occupied.Note));
        var empty = fake.Written["101"][10];
        Assert.Equal(("", "----", "", "", "TL", "------", "", ""),
            (empty.GuestName, empty.GuestCount, empty.Price, empty.Paid, empty.Currency, empty.PaymentMethod, empty.Note, empty.Id));
        Assert.Equal("", fake.Written["102"][10].Paid);
        var expense = Assert.Single(fake.Expenses);
        Assert.Equal(("Faturalar", -25m, "Synthetic negative"), (expense.Category, expense.Amount, expense.Description));
        Assert.Equal(6, fake.ExpenseStart);
        Assert.Equal("Kasa - Giderler", fake.ExpenseTab);
        Assert.NotNull(settings.Values.GetValueOrDefault(GoogleSheetsSettingKeys.LastSuccessUtc));
        Assert.Equal(db.Expenses.Max(e => e.Id).ToString(), settings.Values[GoogleSheetsSettingKeys.LastSyncedExpenseId]);
        await sync.SyncNowAsync();
        Assert.Single(fake.Expenses); // Son gider Id'si ikinci eklemeyi engeller.

        fake.FailRoom = "101";
        result = await sync.SyncNowAsync();
        Assert.Equal(GoogleSheetsSyncOutcome.Partial, result.Outcome);
        Assert.Contains(result.Lines, l => l.Kind == GoogleSheetsLineKind.Error);
        Assert.DoesNotContain("PRIVATE KEY", result.Serialize());
    }

    [Fact]
    public async Task Rest_protocol_preserves_cells_first_date_duplicate_and_expense_source_without_external_traffic()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options, new TenantScope(Guid.NewGuid()));
        var store = new TenantGoogleSheetsCredentialStore(db, new TenantSensitiveDataProtector(db, new EphemeralDataProtectionProvider()));
        await store.SaveAsync(AccountJson());
        var wire = new Wire(); var tokens = new Tokens();
        using var http = new HttpClient(wire);
        var client = new GoogleSheetsClient(http, store, new Settings(), tokens);
        var map = await client.GetDateRowMapAsync("10'1");
        Assert.Equal(2, map.Values.Single()); // Başlık + iki aynı tarih: ilk görünür satır.
        await client.WriteRoomDaysAsync("10'1", new() { [2] = new RoomDayRow { GuestName = "Synthetic", GuestCount = "2 Kişi", Price = "501", Paid = "301", Currency = "EUR", PaymentMethod = "BANKA HAVALESİ", Note = "Note", Id = "17" } });
        using var body = JsonDocument.Parse(wire.Bodies.Last());
        Assert.Equal("USER_ENTERED", body.RootElement.GetProperty("valueInputOption").GetString());
        var cells = body.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(new[] { "F", "G", "N", "O", "P", "Q", "S", "T" }, cells.Select(c => c.GetProperty("range").GetString()!["'10''1'!".Length..^1]));
        Assert.Equal(new[] { "Synthetic", "2 Kişi", "501", "301", "EUR", "BANKA HAVALESİ", "Note", "17" },
            cells.Select(c => c.GetProperty("values")[0][0].GetString()));
        await client.WriteExpenseRowsAsync("Kasa - Giderler", 6, [new ExpenseRow { Date = new DateTime(2026,1,1), Amount = -25, Category = "Faturalar", Description = "Synthetic" }]);
        using var expense = JsonDocument.Parse(wire.Bodies.Last());
        var values = expense.RootElement.GetProperty("data")[0].GetProperty("values")[0];
        Assert.Equal("01.01.2026", values[0].GetString()); Assert.Equal(-25, values[1].GetDecimal());
        Assert.Equal("Faturalar", values[3].GetString()); Assert.Equal("samplehouse", values[4].GetString());
        Assert.All(wire.Uris, u => Assert.Equal("sheets.googleapis.com", u.Host));
        Assert.Equal(1, tokens.Calls);
        wire.Fail = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDateRowMapAsync("101"));
        Assert.Equal("GOOGLE_SHEETS_REQUEST_FAILED", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task Imported_enabled_settings_without_json_and_other_missing_requirements_make_zero_requests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var tenant = new TenantScope(Guid.NewGuid());
        await using var db = new ApplicationDbContext(options, tenant);
        db.Tenants.Add(new Tenant { Id = tenant.Id, Slug = "synthetic", Name = "Synthetic", IsActive = true }); await db.SaveChangesAsync();
        var credentials = new TenantGoogleSheetsCredentialStore(db, new TenantSensitiveDataProtector(db, new EphemeralDataProtectionProvider()));
        var settings = new Settings(); var fake = new FakeSheets(DateTime.Today);
        var sync = new GoogleSheetsSyncService(db, settings, credentials, fake, tenant, NullLogger<GoogleSheetsSyncService>.Instance);
        Assert.Contains("JSON", (await sync.SyncNowAsync()).Error);
        Assert.Equal(0, fake.Calls);
        await credentials.SaveAsync(AccountJson());
        settings.Values[GoogleSheetsSettingKeys.SyncEnabled] = "false";
        Assert.Equal("Senkron kapalı.", (await sync.SyncNowAsync()).Error);
        settings.Values[GoogleSheetsSettingKeys.SyncEnabled] = "true";
        settings.Values[GoogleSheetsSettingKeys.SpreadsheetId] = "";
        Assert.Contains("Tablo", (await sync.SyncNowAsync()).Error);
        Assert.Equal(0, fake.Calls);
    }

    internal sealed record TenantScope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "synthetic-owner";
    }
    internal sealed class Settings : ISiteSettingService
    {
        public Dictionary<string, string?> Values { get; } = new() { [GoogleSheetsSettingKeys.SyncEnabled] = "true", [GoogleSheetsSettingKeys.SpreadsheetId] = "synthetic-spreadsheet" };
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetValueAsync(string key, string? value) { Values[key] = value; return Task.CompletedTask; }
    }
    internal sealed class FakeSheets(DateTime day) : IGoogleSheetsClient
    {
        public int Calls; public string? FailRoom;
        public Dictionary<string, Dictionary<int, RoomDayRow>> Written { get; } = [];
        public List<ExpenseRow> Expenses { get; } = [];
        public int ExpenseStart; public string? ExpenseTab;
        public Task<Dictionary<DateTime, int>> GetDateRowMapAsync(string tabName)
        {
            Calls++;
            if (tabName == FailRoom) throw new InvalidOperationException("PRIVATE KEY synthetic error that must not escape");
            return Task.FromResult(Enumerable.Range(-2, 4).ToDictionary(i => day.AddDays(i), i => 10 + i));
        }
        public Task<Dictionary<int, string>> GetColumnValuesAsync(string tabName, string columnLetter)
        { Calls++; return Task.FromResult(new Dictionary<int, string> { [1] = "Tarih", [5] = "Synthetic existing" }); }
        public Task WriteRoomDaysAsync(string tabName, Dictionary<int, RoomDayRow> rowsByRowNumber)
        { Calls++; Written[tabName] = rowsByRowNumber; return Task.CompletedTask; }
        public Task WriteExpenseRowsAsync(string tabName, int startRow, IReadOnlyList<ExpenseRow> rows)
        { Calls++; ExpenseStart = startRow; ExpenseTab = tabName; Expenses.AddRange(rows); return Task.CompletedTask; }
    }
    private sealed class Tokens : IGoogleSheetsTokenSource
    {
        public int Calls;
        public Task<string> TokenAsync(GoogleSheetsAccount account, CancellationToken ct) { Calls++; return Task.FromResult("synthetic-token"); }
    }
    private sealed class Wire : HttpMessageHandler
    {
        public bool Fail;
        public List<string> Bodies { get; } = [];
        public List<Uri> Uris { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uris.Add(request.RequestUri!);
            if (Fail) return new(HttpStatusCode.Forbidden) { Content = new StringContent("PRIVATE KEY synthetic private remote error") };
            Bodies.Add(request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new(HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Get ? "{\"values\":[[\"Tarih\"],[46000],[46000]]}" : "{}") };
        }
    }
    private sealed class OAuthWire : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = [];
        public string Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uris.Add(request.RequestUri!);
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"synthetic-oauth-token\",\"expires_in\":3600,\"token_type\":\"Bearer\"}") };
        }
    }
}

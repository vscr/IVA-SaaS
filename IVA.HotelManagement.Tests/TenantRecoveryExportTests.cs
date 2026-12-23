using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests : IClassFixture<MigratedPostgreSqlTemplate>
{
    private readonly MigratedPostgreSqlTemplate schema;
    public TenantRecoveryExportTests(MigratedPostgreSqlTemplate schema) => this.schema = schema;
    private Task<Fixture> CreateFixture() => Fixture.Create(schema);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task EncryptedPackageCoversEveryTenantTableRelationshipsMoneyFilesAndGlobalDependenciesWithoutWrites()
    {
        await using var fixture = await CreateFixture();
        var exporter = new TenantRecoveryExport(fixture.Provider);
        var before = await fixture.DatabaseDigest();
        var package = await exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true);
        var report = package.Report;
        Assert.False(report.RestoreAccepted);
        Assert.False(report.ProductionAccepted);
        Assert.Equal(fixture.A, report.TenantId);
        Assert.True(report.Tables.Count > 40);
        Assert.Equal(1, report.Tables.Single(t => t.Table == "TenantDomains").Rows);
        Assert.Equal(1, report.Tables.Single(t => t.Table == "TenantMemberships").Rows);
        Assert.Equal(3, report.Tables.Single(t => t.Table == "PaymentEntries").Rows);
        Assert.Equal(1, report.Tables.Single(t => t.Table == "TenantIntegrationCredentials").Rows);
        Assert.Equal(2, report.GlobalDependencies); // only referenced Language + Identity account fingerprints
        Assert.Equal(2, report.Files); // includes an unreferenced original; excludes other hotel and global variant cache
        Assert.Equal(225.25m, report.LedgerTotalTry);
        Assert.Equal(new RecoveryCurrencyTotal("EUR", 800m), Assert.Single(report.ReservationTotals));
        Assert.Equal(new RecoveryCurrencyTotal("USD", 100m), Assert.Single(report.PaymentAmounts));
        Assert.Equal(new RecoveryCurrencyTotal("USD", 25m), Assert.Single(report.RefundAmounts));

        using var stream = new MemoryStream();
        await package.WriteToAsync(stream);
        var bytes = stream.ToArray();
        Assert.DoesNotContain("SYNTHETIC-GUEST-PRIVATE", Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("SYNTHETIC-FILE-A", Encoding.UTF8.GetString(bytes));
        var safe = JsonSerializer.Serialize(package);
        Assert.DoesNotContain("SYNTHETIC", safe);
        Assert.DoesNotContain("example.test", safe);
        stream.Position = 0;
        var verified = await exporter.VerifyAsync(stream, fixture.A);
        Assert.Equal(JsonSerializer.Serialize(report), JsonSerializer.Serialize(verified));

        // Inspect the authenticated PRIVATE payload only inside this synthetic test; never save it to evidence.
        var payload = OpenPrivate(fixture.Provider, fixture.A, bytes);
        using var doc = JsonDocument.Parse(payload);
        var tableRows = doc.RootElement.GetProperty("Tables").EnumerateArray().ToArray();
        var reservations = tableRows.Single(t => t.GetProperty("Name").GetString() == "Reservations").GetProperty("Rows");
        using var reservation = JsonDocument.Parse(reservations[0].GetString()!);
        Assert.Equal(fixture.RoomId, reservation.RootElement.GetProperty("RoomId").GetInt32());
        Assert.Equal(fixture.ReservationId, reservation.RootElement.GetProperty("Id").GetInt32());
        Assert.Equal(fixture.A, reservation.RootElement.GetProperty("TenantId").GetGuid());
        var sensitive = reservation.RootElement.GetProperty("PassportNumber").GetString()!;
        Assert.Equal("SYNTHETIC-IDENTITY", new TenantSensitiveDataProtector(fixture.Db, fixture.Provider).Unprotect("passport", sensitive));
        Assert.DoesNotContain("SYNTHETIC-GUEST-B", payload);
        Assert.DoesNotContain("SYNTHETIC-FILE-B", payload);
        Assert.DoesNotContain("SYNTHETIC-USER-PASSWORD-HASH", payload); // only fingerprint, not shared Identity secrets
        Assert.DoesNotContain("CACHE-MUST-NOT-EXPORT", payload);
        var entries = tableRows.Single(t => t.GetProperty("Name").GetString() == "PaymentEntries").GetProperty("Rows")
            .EnumerateArray().Select(t => JsonSerializer.Deserialize<JsonElement>(t.GetString()!)).ToArray();
        Assert.Contains(entries, e => e.GetProperty("ReversesEntryId").ValueKind == JsonValueKind.Number
            && e.GetProperty("ReversesEntryId").GetInt32() == fixture.ReversedEntryId);
        Assert.Equal(before, await fixture.DatabaseDigest()); // includes both hotels + ALL shared Identity and catalog rows
        var again = await exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true);
        Assert.Equal(report.Tables, again.Report.Tables);
        Assert.Equal(report.FilesSha256, again.Report.FilesSha256);
        Assert.Equal(report.SchemaSha256, again.Report.SchemaSha256);

        var evidencePath = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-recovery", "export-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(evidencePath)!);
        await File.WriteAllTextAsync(evidencePath, JsonSerializer.Serialize(new
        {
            format = "iva-tenant-offline-export-acceptance-v1", measuredAtUtc = DateTime.UtcNow,
            syntheticDataOnly = true, isolatedPostgreSql = true, fullDatabaseAndOtherTenantUnchanged = true,
            privatePayloadChecked = true, referencesAndReversalPreserved = true,
            restored = false, productionAccepted = false, report
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CopiedKeyringVerifiesButWrongKeyTenantTamperingTruncationAndVersionFailClosed()
    {
        await using var fixture = await CreateFixture();
        var exporter = new TenantRecoveryExport(fixture.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true);
        using var buffer = new MemoryStream();
        await package.WriteToAsync(buffer);
        var bytes = buffer.ToArray();
        var copiedKeys = Path.Combine(fixture.Root, "copied-keys");
        Directory.CreateDirectory(copiedKeys);
        foreach (var path in Directory.EnumerateFiles(fixture.Keys))
            File.Copy(path, Path.Combine(copiedKeys, Path.GetFileName(path)));
        var copied = DataProtectionProvider.Create(new DirectoryInfo(copiedKeys), b => b.SetApplicationName("IVA.RecoveryTests"));
        var verified = await new TenantRecoveryExport(copied).VerifyAsync(new MemoryStream(bytes), fixture.A);
        Assert.Equal(package.Report.FilesSha256, verified.FilesSha256);
        // The original tenant purpose still works after moving keys; another tenant cannot decrypt it.
        var privatePayload = OpenPrivate(copied, fixture.A, bytes);
        using (var doc = JsonDocument.Parse(privatePayload))
        {
            var row = doc.RootElement.GetProperty("Tables").EnumerateArray().Single(t => t.GetProperty("Name").GetString() == "Reservations")
                .GetProperty("Rows")[0].GetString()!;
            var passport = JsonSerializer.Deserialize<JsonElement>(row).GetProperty("PassportNumber").GetString()!;
            Assert.Equal("SYNTHETIC-IDENTITY", new TenantSensitiveDataProtector(fixture.Db, copied).Unprotect("passport", passport));
            await using var other = fixture.Context(fixture.B);
            Assert.Throws<InvalidOperationException>(() => new TenantSensitiveDataProtector(other, copied).Unprotect("passport", passport));
        }
        await Error("PACKAGE_INVALID", () => new TenantRecoveryExport(new EphemeralDataProtectionProvider())
            .VerifyAsync(new MemoryStream(bytes), fixture.A));
        await Error("PACKAGE_INVALID", () => exporter.VerifyAsync(new MemoryStream(bytes), fixture.B));
        var corrupt = (byte[])bytes.Clone();
        corrupt[^10] ^= 0x40;
        await Error("PACKAGE_INVALID", () => exporter.VerifyAsync(new MemoryStream(corrupt), fixture.A));
        await Error("PACKAGE_INVALID", () => exporter.VerifyAsync(new MemoryStream(bytes[..^12]), fixture.A));
        corrupt = (byte[])bytes.Clone();
        corrupt[0] ^= 1;
        await Error("PACKAGE_INVALID", () => exporter.VerifyAsync(new MemoryStream(corrupt), fixture.A));
        var wrongApp = DataProtectionProvider.Create(new DirectoryInfo(copiedKeys), b => b.SetApplicationName("Wrong.Application"));
        await Error("PACKAGE_INVALID", () => new TenantRecoveryExport(wrongApp).VerifyAsync(new MemoryStream(bytes), fixture.A));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ActiveSourceDirtyContextTransactionCancellationAndUnknownScopedTableAreRejectedWithoutChanges()
    {
        await using var fixture = await CreateFixture();
        var exporter = new TenantRecoveryExport(fixture.Provider);
        Task<TenantRecoveryPackage> Capture(bool offline = true) => exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, offline);
        await Error("OFFLINE_ACKNOWLEDGEMENT_REQUIRED", () => Capture(false));
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={fixture.A}");
        var before = await fixture.DatabaseDigest();
        await Error("SOURCE_NOT_OFFLINE", () => Capture());
        Assert.Equal(before, await fixture.DatabaseDigest());
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Tenants\" SET \"IsActive\"=FALSE, \"ChannexWebhookEnabled\"=TRUE WHERE \"Id\"={fixture.A}");
        await Error("SOURCE_NOT_OFFLINE", () => Capture());
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Tenants\" SET \"ChannexWebhookEnabled\"=FALSE WHERE \"Id\"={fixture.A}");
        fixture.Db.Rooms.Add(new Room { RoomCode = "dirty", Name = "not saved" });
        await Error("CONTEXT_NOT_CLEAN", () => Capture());
        fixture.Db.ChangeTracker.Clear();
        await using (var tx = await fixture.Db.Database.BeginTransactionAsync())
            await Error("CONTEXT_NOT_CLEAN", () => Capture());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true, cancellation.Token));
        Assert.Null(fixture.Db.Database.CurrentTransaction);
        await fixture.Db.Database.ExecuteSqlRawAsync("CREATE TABLE \"UnknownTenantBusiness\" (\"TenantId\" uuid NOT NULL)");
        before = await fixture.DatabaseDigest();
        await Error("TENANT_TABLE_COVERAGE_MISMATCH", () => Capture());
        Assert.Equal(before, await fixture.DatabaseDigest());
        await fixture.Db.Database.ExecuteSqlRawAsync("DROP TABLE \"UnknownTenantBusiness\"");
        Assert.NotNull(await Capture()); // failures leave connection/transaction reusable
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("foreign", "FOREIGN_OR_LEGACY_UPLOAD_REFERENCE")]
    [InlineData("legacy", "FOREIGN_OR_LEGACY_UPLOAD_REFERENCE")]
    [InlineData("missing", "UPLOAD_REFERENCE_MISSING")]
    [InlineData("traversal", "FILE_PATH_INVALID")]
    [InlineData("encoded", "FILE_PATH_INVALID")]
    public async Task NestedSettingsCannotHideForeignMissingOrUnsafeFileReferences(string kind, string code)
    {
        await using var fixture = await CreateFixture();
        var reference = kind switch
        {
            "foreign" => $"/uploads/tenants/{fixture.B:N}/rooms/original.txt",
            "legacy" => "/uploads/rooms/legacy.jpg",
            "missing" => $"/uploads/tenants/{fixture.A:N}/rooms/missing.jpg",
            "traversal" => $"/uploads/tenants/{fixture.A:N}/../secret.txt",
            _ => $"/uploads/tenants/{fixture.A:N}/rooms/%2e%2e/secret.txt"
        };
        var setting = await fixture.Db.SiteSettings.SingleAsync();
        setting.Value = JsonSerializer.Serialize(new { slides = new[] { new { image = reference } } });
        await fixture.Db.SaveChangesAsync();
        var before = await fixture.DatabaseDigest();
        await Error(code, () => new TenantRecoveryExport(fixture.Provider).CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true));
        Assert.Equal(before, await fixture.DatabaseDigest());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OversizedOriginalAndDirectoryLinkFailClosedWithoutTouchingFiles()
    {
        await using var fixture = await CreateFixture();
        var exporter = new TenantRecoveryExport(fixture.Provider);
        var oversized = Path.Combine(fixture.TenantFiles(fixture.A), "too-large.bin");
        await using (var file = File.Create(oversized)) file.SetLength(TenantRecoveryExport.MaxFileBytes + 1L);
        await Error("FILE_SIZE_LIMIT", () => exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true));
        Assert.True(File.Exists(oversized));
        File.Delete(oversized); // only the new file this test created
        var link = Path.Combine(fixture.TenantFiles(fixture.A), "foreign-link");
        // Junction creation needs no developer-mode symlink privilege on Windows.
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/c", "mklink", "/J", link, fixture.TenantFiles(fixture.B) },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, fixture.TenantFiles(fixture.B));
        try
        {
            await Error("FILE_LINK_REJECTED", () => exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true));
            await Error("FILE_LINK_REJECTED", () => exporter.CaptureOfflineCopyAsync(fixture.Db, Path.Combine(link, "nested"), true));
            Assert.Equal("SYNTHETIC-FILE-B", await File.ReadAllTextAsync(Path.Combine(fixture.TenantFiles(fixture.B), "rooms", "original.txt")));
        }
        finally { Directory.Delete(link); } // unlink only; never recursively walk another hotel
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task NewPhysicalColumnsArePreservedAndOversizedRowsAreRejectedRatherThanTruncated()
    {
        await using var fixture = await CreateFixture();
        var exporter = new TenantRecoveryExport(fixture.Provider);
        var original = await exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true);
        await fixture.Db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Rooms\" ADD COLUMN \"RecoveryNewField\" text NOT NULL DEFAULT 'SYNTHETIC-NEW-FIELD'");
        var package = await exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true);
        Assert.NotEqual(original.Report.SchemaSha256, package.Report.SchemaSha256);
        using var stream = new MemoryStream();
        await package.WriteToAsync(stream);
        Assert.Contains("SYNTHETIC-NEW-FIELD", OpenPrivate(fixture.Provider, fixture.A, stream.ToArray()));
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Rooms\" SET \"RecoveryNewField\"=repeat('x',1048577) WHERE \"TenantId\"={fixture.A}");
        var before = await fixture.DatabaseDigest();
        await Error("ROW_SIZE_LIMIT", () => exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true));
        Assert.Equal(before, await fixture.DatabaseDigest());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AuthenticatedMalformedContentsStillFailTenantFileHashPathAndVersionValidation()
    {
        await using var fixture = await CreateFixture();
        var exporter = new TenantRecoveryExport(fixture.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(fixture.Db, fixture.Uploads, true);
        using var buffer = new MemoryStream();
        await package.WriteToAsync(buffer);
        var original = OpenPrivate(fixture.Provider, fixture.A, buffer.ToArray());
        foreach (var scenario in new[] { "tenant", "hash", "path", "version" })
        {
            var snapshot = JsonNode.Parse(original)!;
            var expected = "PACKAGE_INVALID";
            switch (scenario)
            {
                case "tenant":
                    var table = snapshot["Tables"]!.AsArray().Single(t => t!["Name"]!.GetValue<string>() == "Rooms")!;
                    var row = JsonNode.Parse(table["Rows"]![0]!.GetValue<string>())!;
                    row["TenantId"] = fixture.B;
                    table["Rows"]![0] = row.ToJsonString();
                    expected = "PACKAGE_TENANT_MISMATCH";
                    break;
                case "hash": snapshot["Files"]![0]!["Sha256"] = new string('0', 64); expected = "FILE_INTEGRITY_FAILED"; break;
                case "path": snapshot["Files"]![0]!["Path"] = "../foreign.txt"; expected = "FILE_PATH_INVALID"; break;
                case "version": snapshot["Version"] = 999; break;
            }
            var forged = "IVA-TENANT-EXPORT-1\n"u8.ToArray().Concat(fixture.Provider
                .CreateProtector("IVA.TenantRecovery.OfflineExport.v1", fixture.A.ToString("N"))
                .Protect(Encoding.UTF8.GetBytes(snapshot.ToJsonString()))).ToArray();
            await Error(expected, () => exporter.VerifyAsync(new MemoryStream(forged), fixture.A));
        }
    }

    [Theory]
    [InlineData("Host=localhost;Database=IVA_SaaS_Demo;Username=postgres;Password=private")]
    [InlineData("Host=example.test;Database=IVA_TenantRecovery_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa;Username=postgres;Password=private")]
    [InlineData("Host=localhost;Database=IVA_TenantRecovery_nearly;Username=postgres;Password=private")]
    public async Task NormalDemoRemoteOrMalformedDatabaseNeverConnects(string connection)
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options,
            new Scope(Guid.NewGuid()));
        await Error("SOURCE_NOT_ISOLATED_REHEARSAL", () => new TenantRecoveryExport(new EphemeralDataProtectionProvider())
            .CaptureOfflineCopyAsync(db, Path.GetTempPath(), true));
        Assert.Equal(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }

    private static string OpenPrivate(IDataProtectionProvider provider, Guid tenant, byte[] package) => Encoding.UTF8.GetString(
        provider.CreateProtector("IVA.TenantRecovery.OfflineExport.v1", tenant.ToString("N"))
            .Unprotect(package["IVA-TENANT-EXPORT-1\n"u8.Length..]));
    private static async Task Error(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<TenantRecoveryException>(action);
        Assert.Equal(code, error.Code);
        Assert.Null(error.InnerException);
    }
    private static string FindRepo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "IVA.HotelManagement.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Test repository missing");
    }
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string database = "IVA_TenantRecovery_" + Guid.NewGuid().ToString("N");
        public MigratedPostgreSqlTemplate Schema { get; }
        private Fixture(MigratedPostgreSqlTemplate schema) => Schema = schema;
        public Guid A { get; } = Guid.NewGuid();
        public Guid B { get; } = Guid.NewGuid();
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "iva-recovery-" + Guid.NewGuid().ToString("N"));
        public string Uploads => Path.Combine(Root, "uploads");
        public string Keys => Path.Combine(Root, "keys");
        public IDataProtectionProvider Provider { get; private set; } = null!;
        public ApplicationDbContext Db { get; private set; } = null!;
        public int RoomId, ReservationId, ReversedEntryId;
        public ApplicationDbContext Context(Guid id) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options, new Scope(id));
        public string TenantFiles(Guid id) => Path.Combine(Uploads, "tenants", id.ToString("N"));
        public static async Task<Fixture> Create(MigratedPostgreSqlTemplate schema)
        {
            var f = new Fixture(schema);
            try
            {
                Directory.CreateDirectory(f.Keys);
                f.Provider = DataProtectionProvider.Create(new DirectoryInfo(f.Keys), b => b.SetApplicationName("IVA.RecoveryTests"));
                f.Db = f.Context(f.A);
                await schema.CreateDatabaseAsync(f.database);
                await f.Db.Database.MigrateAsync(); // Check the cloned migration history before per-test seed.
                var user = new ApplicationUser { UserName = "synthetic@example.test", Email = "synthetic@example.test",
                    FullName = "SYNTHETIC-USER", PasswordHash = "SYNTHETIC-USER-PASSWORD-HASH" };
                var language = new Language { Code = "zz", Name = "Synthetic", NativeName = "Synthetic" };
                f.Db.Users.Add(user);
                f.Db.Languages.Add(language);
                f.Db.Tenants.AddRange(new Tenant { Id = f.A, Name = "Synthetic A", Slug = "synthetic-a" },
                    new Tenant { Id = f.B, Name = "Synthetic B", Slug = "synthetic-b" });
                f.Db.TenantDomains.Add(new TenantDomain { TenantId = f.A, Host = "synthetic-a.example.test", IsPrimary = true });
                f.Db.TenantMemberships.Add(new TenantMembership { TenantId = f.A, UserId = user.Id, Role = TenantRole.Owner });
                await f.Db.SaveChangesAsync();
                foreach (var tenant in new[] { f.A, f.B })
                {
                    var directory = Path.Combine(f.TenantFiles(tenant), "rooms");
                    Directory.CreateDirectory(directory);
                    await File.WriteAllTextAsync(Path.Combine(directory, "original.txt"), tenant == f.A ? "SYNTHETIC-FILE-A" : "SYNTHETIC-FILE-B");
                    await using var db = f.Context(tenant);
                    var room = new Room { Name = "Synthetic room", RoomCode = "101", Capacity = 2,
                        ImageUrl = $"/uploads/tenants/{tenant:N}/rooms/original.txt" };
                    var reservation = new Reservation { Room = room, GuestName = tenant == f.A ? "SYNTHETIC-GUEST-PRIVATE" : "SYNTHETIC-GUEST-B",
                        CheckInDate = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), CheckOutDate = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
                        GuestCount = 2, TotalPrice = 800, Currency = "EUR", PaidAmount = 225.25m,
                        PassportNumber = new TenantSensitiveDataProtector(db, f.Provider).Protect("passport", "SYNTHETIC-IDENTITY") };
                    db.Reservations.Add(reservation);
                    db.RoomImages.Add(new RoomImage { Room = room, FileName = "original.txt", FilePath = room.ImageUrl });
                    db.Translations.Add(new Translation { LanguageId = language.Id, Key = "synthetic", Value = "synthetic translation" });
                    db.SiteSettings.Add(new SiteSetting { Key = "hero_slides", Value = JsonSerializer.Serialize(new[] { new { image = room.ImageUrl } }) });
                    db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = "Fake", ProtectedPayload = "SYNTHETIC-FAKE-CREDENTIAL" });
                    var payment = new Payment { Reservation = reservation, Amount = 100, RefundedAmount = 25, Currency = "USD", Provider = "Fake", Status = "Success" };
                    db.Payments.Add(payment);
                    db.PaymentRefunds.Add(new PaymentRefund { Payment = payment, Reservation = reservation, Amount = 25, Currency = "USD", Status = "Success", Provider = "Fake" });
                    var entry = new PaymentEntry { Reservation = reservation, Amount = 300.25m, Date = new DateTime(2026, 10, 20), Kind = PaymentEntryKind.Collection };
                    db.PaymentEntries.Add(entry);
                    await db.SaveChangesAsync();
                    db.PaymentEntries.AddRange(new PaymentEntry { ReservationId = reservation.Id, Amount = -300.25m, ReversesEntryId = entry.Id, Date = entry.Date, Kind = PaymentEntryKind.Reversal },
                        new PaymentEntry { ReservationId = reservation.Id, Amount = 225.25m, Date = entry.Date, Kind = PaymentEntryKind.Collection });
                    await db.SaveChangesAsync();
                    if (tenant == f.A) { f.RoomId = room.Id; f.ReservationId = reservation.Id; f.ReversedEntryId = entry.Id; }
                }
                await File.WriteAllTextAsync(Path.Combine(f.TenantFiles(f.A), "orphan-original.txt"), "SYNTHETIC-ORPHAN");
                Directory.CreateDirectory(Path.Combine(f.Uploads, ".variants"));
                await File.WriteAllTextAsync(Path.Combine(f.Uploads, ".variants", "old-cache.webp"), "CACHE-MUST-NOT-EXPORT");
                f.Db.ChangeTracker.Clear();
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }

        public async Task<string> DatabaseDigest()
        {
            await using var connection = new NpgsqlConnection(Db.Database.GetConnectionString());
            await connection.OpenAsync();
            var tables = new List<string>();
            await using (var command = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename COLLATE \"C\"", connection))
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            var text = new StringBuilder();
            foreach (var table in tables)
            {
                text.Append(table).Append('\n');
                await using var command = new NpgsqlCommand($"SELECT row_to_json(t)::text FROM public.\"{table.Replace("\"", "\"\"")}\" t ORDER BY row_to_json(t)::text COLLATE \"C\"", connection);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) text.Append(reader.GetString(0)).Append('\n');
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
        public async ValueTask DisposeAsync()
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(database, "^IVA_TenantRecovery_[0-9a-f]{32}$")) throw new InvalidOperationException();
            if (Db != null) { await Db.Database.EnsureDeletedAsync(); await Db.DisposeAsync(); }
            var absoluteRoot = Path.GetFullPath(Root);
            if (!absoluteRoot.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(absoluteRoot).StartsWith("iva-recovery-", StringComparison.Ordinal)) throw new InvalidOperationException();
            if (Directory.Exists(absoluteRoot)) Directory.Delete(absoluteRoot, true);
        }
    }
}

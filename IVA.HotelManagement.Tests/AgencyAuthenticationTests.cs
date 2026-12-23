using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class AgencyAuthenticationTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private const string Password = "SyntheticPassword123!";
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 10, 0, 0, TimeSpan.Zero);
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null; public string? UserId => null;
    }
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid? tenant = null) => new(options, new Scope(tenant ?? A));
    private static AgencyService Service(ApplicationDbContext db, DateTimeOffset? now = null) => new(db,
        new BlockedDateService(db, new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Scope(db.CurrentTenantId))),
        new SubscriptionServiceTests.Frozen(now ?? Now));
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
    private static async Task<AgencyUser> Seed(ApplicationDbContext db, bool password = true)
    {
        var user = new AgencyUser { Name = "Synthetic agent", Phone = "+90 (555) 123-0000" };
        if (password) user.PasswordHash = new PasswordHasher<AgencyUser>().HashPassword(user, Password);
        db.Agencies.Add(new Agency { Name = "Synthetic agency", Users = [user] }); await db.SaveChangesAsync(); return user;
    }

    [Theory]
    [InlineData("")] [InlineData("short1A")] [InlineData("onlylowercase123")]
    [InlineData("ONLYUPPERCASE123")] [InlineData("MissingDigitsHere")]
    public async Task WeakPasswordsCannotBootstrapOrResetAnAccount(string password)
    {
        await using var db = Db(Memory()); var user = await Seed(db); var hash = user.PasswordHash; var stamp = user.SecurityStamp;
        Assert.False((await Service(db).SetPasswordAsync(user.AgencyId, user.Id, password)).Success);
        Assert.False((await Service(db).AddUserAsync(user.AgencyId, new() { Name = "New", Phone = "1234567", Password = password })).Success);
        Assert.Equal(hash, user.PasswordHash); Assert.Equal(stamp, user.SecurityStamp); Assert.Single(await db.AgencyUsers.ToListAsync());
    }

    [Theory]
    [InlineData("legacy")] [InlineData("missing-password")] [InlineData("wrong-password")]
    [InlineData("inactive-user")] [InlineData("inactive-agency")] [InlineData("ambiguous")]
    public async Task PhoneAloneOrInvalidCredentialsNeverStampLogin(string failure)
    {
        await using var db = Db(Memory()); var user = await Seed(db, failure != "legacy");
        if (failure == "inactive-user") user.IsActive = false;
        if (failure == "inactive-agency") user.Agency.IsActive = false;
        if (failure == "ambiguous") user.Agency.Users.Add(new() { Name = "Duplicate", Phone = "+905551230000" });
        await db.SaveChangesAsync();
        var result = await Service(db).LoginAsync("+905551230000", failure == "missing-password" ? "" : failure == "wrong-password" ? "incorrect" : Password);
        Assert.Null(result.Agency); Assert.Null(result.User); Assert.Null(user.Agency.LastLoginAt);
    }

    [Fact]
    public async Task PasswordHashSessionStampAndAccountLockoutWorkWithoutExposingSecrets()
    {
        await using var db = Db(Memory()); var user = await Seed(db); var service = Service(db);
        var login = await service.LoginAsync("+905551230000", Password); Assert.NotNull(login.User);
        Assert.NotEqual(Password, user.PasswordHash); Assert.DoesNotContain(user.PasswordHash!, JsonSerializer.Serialize(login));
        Assert.DoesNotContain(user.SecurityStamp, JsonSerializer.Serialize(login.User));
        for (var i = 0; i < 5; i++) Assert.Null((await service.LoginAsync(user.Phone, "wrong")).User);
        Assert.Equal(Now.UtcDateTime.AddMinutes(15), user.LockoutEndUtc);
        Assert.Null(await service.ValidateSessionAsync(user.AgencyId, user.Id, login.User.SecurityStamp));
        Assert.Null((await Service(db, Now.AddMinutes(14)).LoginAsync(user.Phone, Password)).User);
        Assert.NotNull((await Service(db, Now.AddMinutes(15)).LoginAsync(user.Phone, Password)).User);
        Assert.Null(user.LockoutEndUtc); Assert.Equal(0, user.AccessFailedCount);
    }

    [Theory]
    [InlineData("reset")] [InlineData("revoke")] [InlineData("remove")] [InlineData("agency-toggle")] [InlineData("user-inactive")]
    public async Task CurrentDatabaseStateRevokesPreviousTickets(string change)
    {
        await using var db = Db(Memory()); var user = await Seed(db); var service = Service(db);
        var ticket = (await service.LoginAsync(user.Phone, Password)).User!;
        if (change == "reset") Assert.True((await service.SetPasswordAsync(user.AgencyId, user.Id, "ChangedSynthetic456!")).Success);
        if (change == "revoke") Assert.True(await service.RevokeSessionsAsync(user.AgencyId, user.Id));
        if (change == "remove") Assert.True((await service.RemoveUserAsync(user.Id)).Success);
        if (change == "user-inactive") { user.IsActive = false; await db.SaveChangesAsync(); }
        if (change == "agency-toggle")
        {
            Assert.True((await service.UpdateAsync(user.AgencyId, new() { Name = "Synthetic", IsActive = false })).Success);
            Assert.True((await service.UpdateAsync(user.AgencyId, new() { Name = "Synthetic", IsActive = true })).Success);
        }
        Assert.Null(await service.ValidateSessionAsync(ticket.AgencyId, ticket.Id, ticket.SecurityStamp));
    }

    [Fact]
    public async Task ForeignTenantOrAgencyCannotResetOrUseCredentialsAndNormalizedDuplicatesAreRejected()
    {
        var options = Memory(); await using var a = Db(options); var user = await Seed(a);
        await using var b = Db(options, B); var other = await Seed(b); var hash = user.PasswordHash;
        Assert.False((await Service(b).SetPasswordAsync(user.AgencyId, user.Id, "ChangedSynthetic456!")).Success);
        Assert.False(await Service(b).RevokeSessionsAsync(user.AgencyId, user.Id));
        Assert.Null(await Service(b).ValidateSessionAsync(user.AgencyId, user.Id, user.SecurityStamp));
        Assert.False((await Service(a).SetPasswordAsync(other.AgencyId, user.Id, "ChangedSynthetic456!")).Success);
        Assert.False((await Service(a).AddUserAsync(user.AgencyId, new() { Name = "Duplicate", Phone = "+905551230000", Password = Password })).Success);
        Assert.Equal(hash, user.PasswordHash); Assert.NotNull((await Service(b).LoginAsync(other.Phone, Password)).User);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PostgreSqlConcurrentFailuresCannotLoseTheAccountLockout()
    {
        var options = Sql(); await using var db = Db(options);
        try
        {
            await db.Database.MigrateAsync(); db.Tenants.AddRange(new Tenant { Id = A, Name = "A", Slug = "a" }, new Tenant { Id = B, Name = "B", Slug = "b" }); await db.SaveChangesAsync();
            var user = await Seed(db); var stamp = user.SecurityStamp;
            await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ => { await using var writer = Db(options); Assert.Null((await Service(writer).LoginAsync(user.Phone, "incorrect")).User); }));
            await db.Entry(user).ReloadAsync(); Assert.Equal(Now.UtcDateTime.AddMinutes(15), user.LockoutEndUtc); Assert.NotEqual(stamp, user.SecurityStamp);
            Assert.Null((await Service(db).LoginAsync(user.Phone, Password)).User); Assert.Null(user.Agency.LastLoginAt);
            await using var other = Db(options, B); var foreign = await Seed(other); Assert.NotNull((await Service(other).LoginAsync(foreign.Phone, Password)).User);
            Assert.True((await Service(db).SetPasswordAsync(user.AgencyId, user.Id, "ChangedSynthetic456!")).Success);
            Assert.Null((await Service(db).LoginAsync(user.Phone, Password)).User); Assert.NotNull((await Service(db).LoginAsync(user.Phone, "ChangedSynthetic456!")).User);
            Assert.Empty(await db.PaymentEntries.ToListAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PostgreSqlUpgrade42To43PreservesLegacyUsersButRequiresPasswordBootstrap()
    {
        var options = Sql(); await using var db = Db(options);
        try
        {
            var migrator = db.GetService<IMigrator>(); await migrator.MigrateAsync("20261026224358_AddAgencyConfirmationAndLastLogin");
            await LegacyTenantRows.InsertAsync(db, A, "a", "A");
            var agency = new Agency { Name = "Existing", CanCreateConfirmedReservations = true }; db.Agencies.Add(agency); await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""INSERT INTO "AgencyUsers" ("TenantId","AgencyId","Name","Phone","IsActive","CreatedAt") VALUES ({0},{1},'Existing agent','5550000000',true,{2})""", A, agency.Id, Now.UtcDateTime);
            await migrator.MigrateAsync(); Assert.Equal(51,(await db.Database.GetAppliedMigrationsAsync()).Count()); Assert.False(db.Database.HasPendingModelChanges());
            var user = await db.AgencyUsers.SingleAsync(); Assert.Equal("Existing agent", user.Name); Assert.Null(user.PasswordHash); Assert.Null(user.LockoutEndUtc); Assert.Equal(0, user.AccessFailedCount);
            Assert.Null((await Service(db).LoginAsync(user.Phone, Password)).User); Assert.Null(agency.LastLoginAt);
            Assert.True((await Service(db).SetPasswordAsync(agency.Id, user.Id, Password)).Success);
            Assert.NotNull((await Service(db).LoginAsync(user.Phone, Password)).User); Assert.True(agency.CanCreateConfirmedReservations);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static DbContextOptions<ApplicationDbContext> Sql() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql($"Host=localhost;Database=IVA_TenantIsolation_{Guid.NewGuid():N};Username=postgres;Password=postgres").Options;
}

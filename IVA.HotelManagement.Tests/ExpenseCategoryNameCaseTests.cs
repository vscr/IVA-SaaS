using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026: gider kategorisi adında büyük/küçük harf farkı yeni kategori sayılmaz ("yakıt" = "Yakıt" = "YAKIT", Türkçe İ/ı).
public sealed class ExpenseCategoryNameCaseTests
{
    private sealed class CategoryTenant : ITenantContext
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "kategori", "Kategori Otel", "Europe/Istanbul");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => null;
    }

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase("iva-expcat-" + Guid.NewGuid().ToString("N")).Options, new CategoryTenant());

    [Theory]
    [InlineData("yakıt")]
    [InlineData("YAKIT")]
    [InlineData(" Yakıt ")]
    public async Task AddRejectsSameNameWithDifferentCase(string name)
    {
        await using var db = Db();
        var service = new ExpenseCategoryService(db);
        var (first, firstError) = await service.AddAsync("Yakıt");
        Assert.Null(firstError);
        Assert.NotNull(first);

        var (second, error) = await service.AddAsync(name);
        Assert.Null(second);
        Assert.Equal("Bu isimde bir gider kategorisi zaten var.", error);
        Assert.Equal(1, await db.ExpenseCategories.CountAsync());
    }

    [Fact]
    public async Task DottedAndDotlessIAreDifferentNamesInTurkish()
    {
        await using var db = Db();
        var service = new ExpenseCategoryService(db);
        Assert.Null((await service.AddAsync("Kira")).Error);
        // Türkçede "KİRA" = "kira", ama "KIRA" = "kıra": ayrı ad.
        Assert.NotNull((await service.AddAsync("KİRA")).Error);
        Assert.Null((await service.AddAsync("KIRA")).Error);
    }

    [Fact]
    public async Task CreateAndUpdateUseTheSameRule()
    {
        await using var db = Db();
        var service = new ExpenseCategoryService(db);
        Assert.True((await service.CreateAsync(new ExpenseCategoryManageDto { Name = "Elektrik" })).Success);
        Assert.True((await service.CreateAsync(new ExpenseCategoryManageDto { Name = "Su" })).Success);
        Assert.False((await service.CreateAsync(new ExpenseCategoryManageDto { Name = "elektrik" })).Success);

        var su = await db.ExpenseCategories.AsNoTracking().SingleAsync(c => c.Name == "Su");
        var rename = await service.UpdateAsync(new ExpenseCategoryManageDto { Id = su.Id, Name = "ELEKTRİK", IsActive = true });
        Assert.False(rename.Success);
        // Kendi adının harf düzeltmesi serbest.
        Assert.True((await service.UpdateAsync(new ExpenseCategoryManageDto { Id = su.Id, Name = "SU", IsActive = true })).Success);
    }
}

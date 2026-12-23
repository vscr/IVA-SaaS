extern alias WebHost;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using AgencyPortalController = WebHost::IVA.HotelManagement.Web.Controllers.AgencyPortalController;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class AgencyRulesTests
{
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    [Fact]
    public async Task AllFourPortalReadEndpointsRejectInactiveAgencyBeforeReadingBusinessData()
    {
        var tenant = new Scope(Guid.NewGuid());
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        var agency = new Agency { Name = "Inactive", IsActive = false };
        db.Agencies.Add(agency);
        await db.SaveChangesAsync();
        var controller = new AgencyPortalController(null!, null!, null!, null!, db, null!, tenant)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = AgencyPortalSession.Principal(tenant.Id, new AgencyUserDto { Id = 1, AgencyId = agency.Id, Name = "User", SecurityStamp = "synthetic" })
                }
            }
        };

        Assert.IsType<NotFoundResult>(await controller.Search(default, default, 2, 0, null, null!, null!, null!));
        Assert.IsType<NotFoundResult>(await controller.Statement(null, null));
        Assert.IsType<NotFoundResult>(await controller.CalendarData(1, 2026, 12));
        Assert.IsType<NotFoundResult>(await controller.CalculatePrice(1, "2026-12-01", "2026-12-02", 2, null));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CancellationMailRespectsSettingsEncodesNamesAndRetriesFailure(bool enabled, bool cancellationEnabled)
    {
        var scope = new Scope(Guid.NewGuid());
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var mail = new Mail { Enabled = enabled };
        var settings = new Dictionary<string, string?> { ["notify_cancellation"] = cancellationEnabled.ToString().ToLowerInvariant() };
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ITenantContext>(scope);
        services.AddScoped(_ => new ApplicationDbContext(options, scope));
        services.AddSingleton<IEmailService>(mail);
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(settings)));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ =>
            Task.FromResult(new SmtpSettings { AdminEmail = "owner@example.test" })));
        services.AddSingleton<ITenantSiteAddress>(new SiteAddress());
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        services.AddScoped<NotificationOutboxProcessor>();
        await using var root = services.BuildServiceProvider();
        await using var deliveryScope = root.CreateAsyncScope();
        var sp = deliveryScope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        const string hostile = "O'Brien \"Q\" </script><script>alert(1)</script>";
        var reservation = new Reservation
        {
            Room = new Room { Name = "<Room>", RoomCode = "101" }, Agency = new Agency { Name = "<Agency>" },
            GuestName = hostile, GuestEmail = "guest@example.test", CheckInDate = DateTime.Today.AddDays(1),
            CheckOutDate = DateTime.Today.AddDays(3), Status = ReservationStatus.Cancelled
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        new NotificationOutboxService(db).Enqueue(NotificationOutboxKind.AgencyCancellation, "agency:test",
            new AgencyCancellationPayload(reservation.Id));
        await db.SaveChangesAsync();
        mail.Failure = true;
        var processor = sp.GetRequiredService<NotificationOutboxProcessor>();
        var item = await db.NotificationOutbox.SingleAsync();
        var shouldSend = enabled && cancellationEnabled;
        Assert.Equal(shouldSend ? 0 : 1, await processor.ProcessDueAsync(default));
        if (!shouldSend)
        {
            Assert.Empty(mail.Deliveries);
            Assert.Equal(NotificationOutboxStatus.Completed, item.Status);
            return;
        }

        Assert.Equal(NotificationOutboxStatus.Pending, item.Status);
        Assert.Equal("InvalidOperationException", item.LastError);
        mail.Failure = false;
        item.AvailableAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Equal(1, await processor.ProcessDueAsync(default));
        var sent = Assert.Single(mail.Deliveries);
        Assert.Equal("owner@example.test", sent.Address);
        Assert.Contains("Acente iptali", sent.Subject);
        Assert.Contains("Acente rezervasyonu iptal etti", sent.Html);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(hostile), sent.Html);
        Assert.Contains("&lt;Agency&gt;", sent.Html);
        Assert.Contains("&lt;Room&gt;", sent.Html);
        Assert.Contains($"https://synthetic.example.test/Admin/ReservationManagement/Detail/{reservation.Id}", sent.Html);
        Assert.DoesNotContain("<script>", sent.Html);
        Assert.Equal(NotificationOutboxStatus.Completed, item.Status);
        Assert.Equal(0, await processor.ProcessDueAsync(default));
        Assert.Single(mail.Deliveries);
    }

    private sealed class SiteAddress : ITenantSiteAddress
    {
        public Task<string?> GetBaseUrlAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("https://synthetic.example.test");
    }

    private sealed class Mail : IEmailService
    {
        public bool Enabled { get; init; }
        public bool Failure { get; set; }
        public List<(string Address, string Subject, string Html)> Deliveries { get; } = [];
        public Task<bool> IsEnabledAsync() => Task.FromResult(Enabled);
        public Task<(bool Success, string? Error)> SendEmailAsync(string address, string name, string subject, string html)
        {
            if (Failure) return Task.FromResult((false, (string?)"Synthetic failure"));
            Deliveries.Add((address, subject, html));
            return Task.FromResult((true, (string?)null));
        }
    }
}

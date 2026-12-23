using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Controllers.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexWebhookTests
{
    private static readonly Guid PropertyId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid TenantId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private const string Secret = "a-32-character-minimum-webhook-secret";

    [Fact]
    public async Task AuthenticatedBookingWebhookQueuesTenantWakeup()
    {
        var queue = new ChannexWebhookQueue();
        var controller = await ControllerAsync(queue, Secret);
        var result = await controller.Receive(new ChannexWebhookEnvelope
        {
            Event = "booking",
            PropertyId = PropertyId.ToString("D")
        }, default);

        Assert.IsType<AcceptedResult>(result);
        Assert.Equal(1, queue.PendingCount);
        Assert.IsType<AcceptedResult>(await controller.Receive(new ChannexWebhookEnvelope
        {
            Event = "booking_modification", PropertyId = PropertyId.ToString("D")
        }, default));
        Assert.Equal(1, queue.PendingCount); // duplicate wake-ups are coalesced per tenant
    }

    [Fact]
    public async Task AuthenticatedUnrelatedEventIsAcceptedWithoutStartingBookingPull()
    {
        var queue = new ChannexWebhookQueue();
        var controller = await ControllerAsync(queue, Secret);
        Assert.IsType<AcceptedResult>(await controller.Receive(new ChannexWebhookEnvelope
        {
            Event = "ari", PropertyId = PropertyId.ToString("D")
        }, default));
        Assert.Equal(0, queue.PendingCount);
    }

    [Theory]
    [InlineData("wrong-secret", "11111111-1111-4111-8111-111111111111", typeof(UnauthorizedResult))]
    [InlineData(Secret, "33333333-3333-4333-8333-333333333333", typeof(NotFoundResult))]
    public async Task RejectsUnauthenticatedOrForeignPropertyWebhook(string secret, string propertyId, Type expected)
    {
        var controller = await ControllerAsync(new ChannexWebhookQueue(), secret);
        var result = await controller.Receive(new ChannexWebhookEnvelope { Event = "booking", PropertyId = propertyId }, default);
        Assert.IsType(expected, result);
    }

    [Fact]
    public async Task PlatformDisabledWebhookDoesNotQueueEvenWithValidSecret()
    {
        var queue = new ChannexWebhookQueue();
        var controller = await ControllerAsync(queue, Secret, platformEnabled: false);
        Assert.IsType<NotFoundResult>(await controller.Receive(new ChannexWebhookEnvelope
        {
            Event = "booking", PropertyId = PropertyId.ToString("D")
        }, default));
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task RevokedModuleEntitlementDoesNotQueueWebhook()
    {
        var queue = new ChannexWebhookQueue();
        var controller = await ControllerAsync(queue, Secret, moduleEnabled: false);
        Assert.IsType<NotFoundResult>(await controller.Receive(new ChannexWebhookEnvelope
        {
            Event = "booking", PropertyId = PropertyId.ToString("D")
        }, default));
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public void SecretComparisonIsExactAndOptionsRequireStrongConfiguredSecret()
    {
        Assert.True(ChannexWebhookController.SecretMatches(Secret, Secret));
        Assert.False(ChannexWebhookController.SecretMatches(Secret.ToUpperInvariant(), Secret));
        var options = new ChannexOptions { ApiKey = "key", PropertyId = PropertyId.ToString(), WebhookSecret = "short" };
        Assert.Throws<ChannexStagingException>(options.Validate);
    }

    private static async Task<ChannexWebhookController> ControllerAsync(ChannexWebhookQueue queue, string suppliedSecret,
        bool platformEnabled = true, bool moduleEnabled = true)
    {
        var options = Options.Create(new ChannexOptions
        {
            ApiKey = "api-key",
            PropertyId = PropertyId.ToString("D"),
            WebhookSecret = Secret
        });
        var tenant = new TestTenant();
        var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new ApplicationDbContext(dbOptions, tenant);
        db.Tenants.Add(new Tenant
        {
            Id = TenantId, Slug = "webhook-test", Name = "Webhook Test", IsActive = true,
            ChannexWebhookEnabled = platformEnabled,
            ChannexWebhookPropertyId = PropertyId.ToString("D"),
            ChannexWebhookCallbackUrl = "https://hotel.example.test/api/channex/webhook"
        });
        await db.SaveChangesAsync();
        var controller = new ChannexWebhookController(options, tenant, queue, db, new TestModules(moduleEnabled))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Host = new HostString("hotel.example.test");
        controller.Request.Headers[ChannexWebhookController.SecretHeader] = suppliedSecret;
        return controller;
    }

    private sealed class TestTenant : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(TenantId, "webhook-test", "Webhook Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed record TestModules(bool Enabled) : IModuleService
    {
        public Task<bool> IsEnabledAsync(string moduleKeyOrSettingKey) => Task.FromResult(Enabled);
        public Task<Dictionary<string, bool>> GetModuleStatesAsync() =>
            Task.FromResult(new Dictionary<string, bool>
            {
                [IVA.HotelManagement.Core.Constants.ModuleKeys.ChannelChannex] = Enabled
            });
    }
}

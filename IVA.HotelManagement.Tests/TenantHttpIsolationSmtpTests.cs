using System.Collections.Concurrent;
using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SmtpOwnerAdministratorOnlyPasswordNeverRenderedLoggedOrSharedBetweenTenants()
    {
        var logs = new SmtpLogCapture();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => s.AddSingleton<ILoggerProvider>(logs));
        var a = await HotelAsync(host, "smtp-a"); var b = await HotelAsync(host, "smtp-b");
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email); await IsolatedSaasHost.LoginAsync(cb, b.Email);
        const string secret = "Synthetic-SMTP-password-A!";
        var form = new Dictionary<string, string> { ["enabled"] = "true", ["host"] = "a.synthetic.smtp.test", ["port"] = "587",
            ["securityMode"] = "StartTls", ["username"] = "synthetic-a", ["password"] = secret, ["fromEmail"] = "a@example.test",
            ["fromName"] = "Synthetic A", ["adminEmails"] = "owner@example.test", ["reminderDaysBefore"] = "2" };
        using (var saved = await IsolatedSaasHost.PostAsync(ca, "/Admin/EmailNotifications", "/Admin/EmailNotifications/UpdateEmailSettings", form))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        string encrypted;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var mail = await scope.ServiceProvider.GetRequiredService<IMailConfigurationService>().GetSettingsAsync();
            Assert.Equal(secret, mail.Password);
            encrypted = (await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync("smtp_password_protected"))!;
            Assert.DoesNotContain(secret, encrypted);
        }
        var html = await IsolatedSaasHost.PageAsync(ca, "/Admin/EmailNotifications");
        Assert.Contains("a.synthetic.smtp.test", html); Assert.DoesNotContain(secret, html); Assert.DoesNotContain(encrypted, html);
        var other = await IsolatedSaasHost.PageAsync(cb, "/Admin/EmailNotifications");
        Assert.DoesNotContain("a.synthetic.smtp.test", other); Assert.DoesNotContain(secret, other); Assert.DoesNotContain(encrypted, other);
        await MembershipAsync(host, a, TenantRole.Administrator, true);
        using var admin = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(admin, a.Email);
        form["password"] = ""; form["fromName"] = "Synthetic Administrator";
        using (var saved = await IsolatedSaasHost.PostAsync(admin, "/Admin/EmailNotifications", "/Admin/EmailNotifications/UpdateEmailSettings", form))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            Assert.Equal(secret, (await scope.ServiceProvider.GetRequiredService<IMailConfigurationService>().GetSettingsAsync()).Password);
            Assert.Equal(encrypted, await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync("smtp_password_protected"));
        }
        // Invalid submissions never echo the submitted password through ModelState/TempData/HTML.
        form["port"] = "0"; form["password"] = secret;
        using (var invalid = await IsolatedSaasHost.PostAsync(admin, "/Admin/EmailNotifications", "/Admin/EmailNotifications/UpdateEmailSettings", form))
            Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
        Assert.DoesNotContain(secret, await IsolatedSaasHost.PageAsync(admin, "/Admin/EmailNotifications"));
        await MembershipAsync(host, a, TenantRole.Staff, true);
        using var staff = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(staff, a.Email);
        foreach (var action in new[] { "UpdateEmailSettings", "SendTestEmail" })
        {
            using var denied = await staff.PostAsync("/Admin/EmailNotifications/" + action, new FormUrlEncodedContent(form));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using (var denied = await staff.GetAsync("/Admin/EmailNotifications")) Assert.NotEqual(HttpStatusCode.OK, denied.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            Assert.Null(await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync("smtp_password_protected"));
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.DoesNotContain(secret, System.Text.Json.JsonSerializer.Serialize(new
            { SubscriptionChanges = await db.TenantSubscriptionChanges.ToListAsync(), ReservationChanges = await db.ReservationChanges.ToListAsync() }));
        }
        Assert.DoesNotContain(logs.Lines, l => l.Contains(secret) || l.Contains(encrypted));
        await EvidenceAsync("smtp-access", new { ownerAndAdministratorSave = true, staffDirectPost403 = true,
            blankPasswordPreserved = true, passwordAbsentFromHtmlLogsAudit = true, tenants = 2 });
    }

    private sealed class SmtpLogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string name) => new Sink(Lines);
        public void Dispose() { }
        private sealed class Sink(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => lines.Enqueue(formatter(state, exception) + exception?.ToString());
        }
    }
}

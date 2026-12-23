using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Services;

public class MailConfigurationService : IMailConfigurationService
{
    private const string PasswordPurpose = "IVA.HotelManagement.SmtpPassword.v1";
    private readonly ISiteSettingService _settingService;
    private readonly SmtpSettings _fallback;
    private readonly IDataProtector _protector;

    public MailConfigurationService(
        ISiteSettingService settingService,
        IOptions<SmtpSettings> fallback,
        IDataProtectionProvider dataProtectionProvider,
        ITenantContext tenant)
    {
        _settingService = settingService;
        _fallback = fallback.Value;
        var id = tenant.Tenant.Id;
        _protector = id == IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.TenantId
            ? dataProtectionProvider.CreateProtector(PasswordPurpose)
            : dataProtectionProvider.CreateProtector(PasswordPurpose, id.ToString("N"));
    }

    public async Task<SmtpSettings> GetSettingsAsync()
    {
        var values = await _settingService.GetAllAsync();
        var protectedPassword = values.GetValueOrDefault("smtp_password_protected");

        var password = _fallback.Password;
        if (!string.IsNullOrWhiteSpace(protectedPassword))
        {
            try
            {
                password = _protector.Unprotect(protectedPassword);
            }
            catch
            {
                password = string.Empty;
            }
        }

        return new SmtpSettings
        {
            Host = Value(values, "smtp_host", _fallback.Host),
            Port = IntValue(values, "smtp_port", _fallback.Port > 0 ? _fallback.Port : 587),
            Username = Value(values, "smtp_username", _fallback.Username),
            Password = password,
            FromEmail = Value(values, "smtp_from_email", _fallback.FromEmail),
            FromName = Value(values, "smtp_from_name", _fallback.FromName),
            SecurityMode = Value(values, "smtp_security_mode", _fallback.SecurityMode),
            UseSsl = BoolValue(values, "smtp_use_ssl", _fallback.UseSsl),
            IsEnabled = BoolValue(values, "smtp_enabled", _fallback.IsEnabled),
            AdminEmail = Value(values, "smtp_admin_emails", _fallback.AdminEmail),
            ReminderDaysBefore = IntValue(values, "smtp_reminder_days", _fallback.ReminderDaysBefore)
        };
    }

    public async Task SaveSettingsAsync(SmtpSettings settings, string? newPassword)
    {
        await _settingService.SetValueAsync("smtp_host", settings.Host.Trim());
        await _settingService.SetValueAsync("smtp_port", settings.Port.ToString());
        await _settingService.SetValueAsync("smtp_username", settings.Username.Trim());
        await _settingService.SetValueAsync("smtp_from_email", settings.FromEmail.Trim());
        await _settingService.SetValueAsync("smtp_from_name", settings.FromName.Trim());
        await _settingService.SetValueAsync("smtp_security_mode", settings.SecurityMode.Trim());
        await _settingService.SetValueAsync("smtp_enabled", settings.IsEnabled ? "true" : "false");
        await _settingService.SetValueAsync("smtp_admin_emails", NormalizeEmails(settings.AdminEmail));
        await _settingService.SetValueAsync("smtp_reminder_days", Math.Clamp(settings.ReminderDaysBefore, 0, 30).ToString());

        if (!string.IsNullOrWhiteSpace(newPassword))
            await _settingService.SetValueAsync("smtp_password_protected", _protector.Protect(newPassword));
    }

    private static string NormalizeEmails(string? emails) => string.Join(",",
        (emails ?? string.Empty)
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static string Value(Dictionary<string, string?> values, string key, string fallback) =>
        values.TryGetValue(key, out var value) && value != null ? value : fallback;

    private static int IntValue(Dictionary<string, string?> values, string key, int fallback) =>
        values.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;

    private static bool BoolValue(Dictionary<string, string?> values, string key, bool fallback) =>
        values.TryGetValue(key, out var value) ? string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) : fallback;
}

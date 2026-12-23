using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IMailConfigurationService
{
    Task<SmtpSettings> GetSettingsAsync();
    Task SaveSettingsAsync(SmtpSettings settings, string? newPassword);
}

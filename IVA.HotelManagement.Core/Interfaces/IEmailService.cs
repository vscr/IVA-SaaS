namespace IVA.HotelManagement.Core.Interfaces;

public interface IEmailService
{
    /// <summary>Tek alıcıya e-posta gönder</summary>
    Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody);

    /// <summary>SMTP ayarları aktif ve kullanılabilir mi?</summary>
    Task<bool> IsEnabledAsync();
}

namespace IVA.HotelManagement.Core.Models;

public class SmtpSettings
{
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string FromEmail { get; set; } = "";
    public string FromName { get; set; } = "";
    public bool UseSsl { get; set; }
    public string SecurityMode { get; set; } = "Auto";
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Virgülle ayrılmış birden fazla admin e-postası desteklenir.
    /// Örnek: "admin@example.com,owner@example.com"
    /// </summary>
    public string AdminEmail { get; set; } = "";

    public int ReminderDaysBefore { get; set; }

    /// <summary>
    /// AdminEmail alanını virgülle ayırıp temizlenmiş liste olarak döner.
    /// </summary>
    public IEnumerable<string> GetAdminEmails()
    {
        if (string.IsNullOrWhiteSpace(AdminEmail))
            return Enumerable.Empty<string>();

        return AdminEmail
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}

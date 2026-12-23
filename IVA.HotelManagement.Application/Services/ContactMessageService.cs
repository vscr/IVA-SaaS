using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Sitedeki iletişim formu (Heritage). Mesaj ve yönetici bildirimi aynı SaveChanges ile yazılır
/// (bildirim kuyruğu); e-posta gitmese de mesaj panelde görünür. Form metni e-postaya
/// HtmlEncode edilerek konur. Tüm sorgular tenant filtresinden geçer.
/// </summary>
public partial class ContactMessageService : IContactMessageService, IContactMessageNotifier
{
    public const int InboxPreviewLength = 90;
    public const int MaxPageSize = 100;

    private readonly ApplicationDbContext _context;
    private readonly NotificationOutboxService _outbox;
    private readonly IEmailService _emailService;
    private readonly IMailConfigurationService _mailConfiguration;
    private readonly ISiteSettingService _settings;

    public ContactMessageService(
        ApplicationDbContext context,
        NotificationOutboxService outbox,
        IEmailService emailService,
        IMailConfigurationService mailConfiguration,
        ISiteSettingService settings)
    {
        _context = context;
        _outbox = outbox;
        _emailService = emailService;
        _mailConfiguration = mailConfiguration;
        _settings = settings;
    }

    // Rezervasyon formundaki kuralların aynısı.
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^\+?[0-9\s\-\(\)]+$")]
    private static partial Regex PhonePattern();

    public async Task<ContactSubmitResult> SubmitAsync(ContactMessageSubmission s, string? language)
    {
        // Bot tuzağı: görünmez alan doluysa kaydetme, ama bota başarılı de (denemeyi sürdürmesin).
        if (!string.IsNullOrWhiteSpace(s.Website))
            return ContactSubmitResult.Ok;

        var name = s.Name?.Trim() ?? string.Empty;
        var email = s.Email?.Trim() ?? string.Empty;
        var phone = string.IsNullOrWhiteSpace(s.Phone) ? null : s.Phone.Trim();
        var message = s.Message?.Trim() ?? string.Empty;

        var errors = new Dictionary<string, string>();
        if (name.Length == 0) errors["Name"] = "validation.name_required";
        else if (name.Length > ContactMessage.NameMax) errors["Name"] = "contact.too_long";

        if (email.Length == 0 || email.Length > ContactMessage.EmailMax || !EmailPattern().IsMatch(email))
            errors["Email"] = "validation.email_invalid";

        if (phone != null)
        {
            var digits = new string(phone.Where(char.IsDigit).ToArray());
            if (phone.Length > ContactMessage.PhoneMax || !PhonePattern().IsMatch(phone) || digits.Length < 8 || digits.Length > 15)
                errors["Phone"] = "validation.phone_invalid";
        }

        if (message.Length == 0) errors["Message"] = "contact.message_required";
        else if (message.Length > ContactMessage.MessageMax) errors["Message"] = "contact.too_long";

        if (!s.AcceptPrivacy) errors["AcceptPrivacy"] = "contact.privacy_required";

        if (errors.Count > 0) return new ContactSubmitResult(false, errors);

        var entity = new ContactMessage
        {
            Name = name,
            Email = email,
            Phone = phone,
            Message = message,
            Language = string.IsNullOrWhiteSpace(language) ? null : language[..Math.Min(5, language.Length)]
        };

        // Kimlik SaveChanges'ten önce bilinmediği için önce mesaj, sonra kimlikli bildirim yazılır;
        // ikisi tek işlemde (bildirim kaybolmaz, mesajsız bildirim kalmaz).
        await using var tx = _context.Database.IsRelational() ? await _context.Database.BeginTransactionAsync() : null;
        _context.ContactMessages.Add(entity);
        await _context.SaveChangesAsync();
        _outbox.Enqueue(NotificationOutboxKind.ContactMessage, $"contact:{entity.Id}",
            new ContactMessagePayload(entity.Id));
        await _context.SaveChangesAsync();
        if (tx != null) await tx.CommitAsync();

        return ContactSubmitResult.Ok;
    }

    // Kuyruk teslimatı. Gönderim hatası fırlatılır → kuyruk artan aralıkla yeniden dener.
    // SMTP kapalıysa ya da alıcı yoksa yeniden denemenin anlamı yok: mesaj zaten panelde.
    public async Task NotifyAdminsAsync(int contactMessageId)
    {
        var m = await GetByIdAsync(contactMessageId);
        if (m == null || !await _emailService.IsEnabledAsync()) return;

        var settings = await _settings.GetAllAsync();
        var recipients = (await _mailConfiguration.GetSettingsAsync()).GetAdminEmails().ToList();
        var contactEmail = settings.GetValueOrDefault("contact_email");
        if (recipients.Count == 0 && !string.IsNullOrWhiteSpace(contactEmail))
            recipients.Add(contactEmail.Trim());
        if (recipients.Count == 0) return;

        var siteName = settings.GetValueOrDefault("site_name");
        var subject = string.IsNullOrWhiteSpace(siteName)
            ? $"Yeni iletişim mesajı: {m.Name}"
            : $"Yeni iletişim mesajı: {m.Name} - {siteName.Trim()}";

        static string E(string? v) => WebUtility.HtmlEncode(v ?? string.Empty);
        var html =
            $"<p><strong>Ad:</strong> {E(m.Name)}<br/>" +
            $"<strong>E-posta:</strong> {E(m.Email)}<br/>" +
            (m.Phone != null ? $"<strong>Telefon:</strong> {E(m.Phone)}<br/>" : "") +
            $"<strong>Dil:</strong> {E(m.Language?.ToUpperInvariant())}</p>" +
            $"<p style=\"white-space:pre-wrap\">{E(m.Message)}</p>" +
            "<p style=\"color:#888;font-size:12px\">Bu mesaj sitedeki iletişim formundan geldi; panelde Misafir Mesajları sayfasında da görünür.</p>";

        foreach (var to in recipients)
        {
            var result = await _emailService.SendEmailAsync(to, to, subject, html);
            if (!result.Success)
                throw new InvalidOperationException("Contact notification delivery failed.");
        }
    }

    // ===== PANEL MESAJ KUTUSU =====
    public async Task<ContactInboxSnapshot> GetInboxAsync(int take = 5)
    {
        var unread = await _context.ContactMessages.AsNoTracking()
            .Where(m => !m.IsRead)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(Math.Clamp(take, 1, 20))
            .Select(m => new { m.Id, m.Name, m.Message, m.CreatedAt })
            .ToListAsync();

        return new ContactInboxSnapshot
        {
            Unread = await CountUnreadAsync(),
            Latest = unread.Select(m => ToInboxItem(m.Id, m.Name, m.Message, m.CreatedAt)).ToList()
        };
    }

    private static ContactInboxItem ToInboxItem(int id, string name, string message, DateTime createdAt)
    {
        var firstLine = string.Join(' ', (message ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return new ContactInboxItem
        {
            Id = id,
            Name = name,
            Preview = firstLine.Length > InboxPreviewLength ? firstLine[..InboxPreviewLength].TrimEnd() + "…" : firstLine,
            CreatedAtUtc = DateTime.SpecifyKind(createdAt, DateTimeKind.Utc)
        };
    }

    public async Task<PagedResult<ContactMessage>> GetPageAsync(int page, int pageSize, bool unreadOnly = false)
    {
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var query = _context.ContactMessages.AsNoTracking();
        if (unreadOnly) query = query.Where(m => !m.IsRead);

        var total = await query.CountAsync();
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, lastPage);

        var items = await query
            .OrderBy(m => m.IsRead)
            .ThenByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return new PagedResult<ContactMessage> { Items = items, TotalCount = total, Page = page, PageSize = pageSize };
    }

    public Task<int> CountUnreadAsync() => _context.ContactMessages.CountAsync(m => !m.IsRead);

    public Task<ContactMessage?> GetByIdAsync(int id) =>
        _context.ContactMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);

    // FindAsync tenant filtresini atlayabilir (izlenen varlık); FirstOrDefault filtreden geçer.
    public async Task<bool> SetReadAsync(int id, bool isRead)
    {
        var m = await _context.ContactMessages.FirstOrDefaultAsync(x => x.Id == id);
        if (m == null) return false;
        if (m.IsRead == isRead) return true;
        m.IsRead = isRead;
        m.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<bool> DeleteAsync(int id)
    {
        var m = await _context.ContactMessages.FirstOrDefaultAsync(x => x.Id == id);
        if (m == null) return false;
        _context.ContactMessages.Remove(m);
        await _context.SaveChangesAsync();
        return true;
    }
}

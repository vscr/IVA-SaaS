using System.Net;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Misafirin üyeliksiz rezervasyon takibi (Heritage, tasarım T2c). Erişim yalnız misafir erişim belirteciyle
/// (tahmin edilemez, tenant filtresinden geçer); ardışık Id kişisel veri vermez. Grup rezervasyonu (aynı GRP anahtarı
/// ve aynı belirteç) misafire tek rezervasyon olarak görünür.
/// </summary>
public class ReservationTrackingService : IReservationTrackingService, IGuestCancellationNotifier
{
    public const int MaxMessageLength = 500;
    private const string GroupKeyPrefix = ReservationGroupKey.Prefix;

    private readonly ApplicationDbContext _context;
    private readonly IReservationService _reservations;
    private readonly NotificationOutboxService _outbox;
    private readonly IEmailService _emailService;
    private readonly IMailConfigurationService _mailConfiguration;
    private readonly ISiteSettingService _settings;
    private readonly ILogger<ReservationTrackingService> _logger;
    private readonly ITenantSiteAddress? _siteAddress;

    public ReservationTrackingService(
        ApplicationDbContext context,
        IReservationService reservations,
        NotificationOutboxService outbox,
        IEmailService emailService,
        IMailConfigurationService mailConfiguration,
        ISiteSettingService settings,
        ILogger<ReservationTrackingService> logger,
        ITenantSiteAddress? siteAddress = null)
    {
        _siteAddress = siteAddress;
        _context = context;
        _reservations = reservations;
        _outbox = outbox;
        _emailService = emailService;
        _mailConfiguration = mailConfiguration;
        _settings = settings;
        _logger = logger;
    }

    private static bool IsGroup(Reservation r) => r.ExternalId?.StartsWith(GroupKeyPrefix, StringComparison.Ordinal) == true;

    // Belirtecin açtığı kayıtlar: ilk oda (Id sırası) ve grupta aynı belirteci taşıyan tüm odalar.
    private async Task<List<Reservation>> LoadMembersAsync(string? accessToken, bool track)
    {
        if (string.IsNullOrEmpty(accessToken) || accessToken.Length > 128)
            return new List<Reservation>();

        IQueryable<Reservation> query = _context.Reservations.Include(r => r.Room);
        if (!track) query = query.AsNoTracking();
        var primary = await query.Where(r => r.GuestAccessToken == accessToken).OrderBy(r => r.Id).FirstOrDefaultAsync();
        if (primary == null || !GuestAccessTokens.Matches(primary.GuestAccessToken, accessToken))
            return new List<Reservation>();
        if (!IsGroup(primary))
            return new List<Reservation> { primary };

        return await query
            .Where(r => r.ExternalId == primary.ExternalId && r.GuestAccessToken == accessToken)
            .OrderBy(r => r.Id)
            .ToListAsync();
    }

    public async Task<ReservationTrackingDto?> GetByAccessTokenAsync(string? accessToken)
    {
        var members = await LoadMembersAsync(accessToken, track: false);
        if (members.Count == 0) return null;

        var reservation = members[0];
        var isGroup = members.Count > 1;
        var memberIds = members.Select(m => m.Id).ToList();
        var refunds = await _context.Payments.AsNoTracking()
            .Where(p => memberIds.Contains(p.ReservationId))
            .Select(p => new { p.RefundedAmount, p.ExchangeRateToTry }).ToListAsync();
        var refunded = refunds.Sum(p => Math.Round(p.RefundedAmount * p.ExchangeRateToTry, 2));

        return new ReservationTrackingDto
        {
            AccessToken = reservation.GuestAccessToken!,
            ReservationId = reservation.Id,
            RoomName = string.Join(" + ", members.Select(m => m.Room.Name)),
            CheckInDate = reservation.CheckInDate,
            CheckOutDate = reservation.CheckOutDate,
            NightCount = (reservation.CheckOutDate - reservation.CheckInDate).Days,
            GuestName = reservation.GuestName,
            GuestCount = members.Sum(m => m.GuestCount),
            ChildCount = members.Sum(m => m.ChildCount),
            StatusRaw = reservation.Status.ToString(),
            PaymentMethodRaw = reservation.PaymentMethod.ToString(),
            TotalPrice = members.Sum(m => m.TotalPrice),
            PaidAmount = members.Sum(m => m.PaidAmount),
            RefundedTotal = Math.Round(refunded, 2),
            CreatedAt = reservation.CreatedAt,
            CancellationRequestedAt = members.Max(m => m.CancellationRequestedAt),
            DirectCancel = reservation.Status == ReservationStatus.Pending
                && !await ReservationExpiryGuard.IsProtectedAsync(_context, reservation, DateTime.UtcNow),
            IsGroup = isGroup,
            Rooms = isGroup
                ? members.Select(m => new ReservationTrackingRoomDto { RoomName = m.Room.Name, GuestCount = m.GuestCount, TotalPrice = m.TotalPrice }).ToList()
                : new List<ReservationTrackingRoomDto>()
        };
    }

    public async Task<string?> FindAccessTokenAsync(int reservationId, string emailOrPhone)
    {
        if (reservationId <= 0 || string.IsNullOrWhiteSpace(emailOrPhone))
            return null;

        var reservation = await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.GuestAccessToken, r.GuestEmail, r.GuestPhone })
            .FirstOrDefaultAsync();
        if (reservation == null || string.IsNullOrEmpty(reservation.GuestAccessToken)) return null;

        var input = emailOrPhone.Trim();

        // E-posta eşleşmesi (büyük/küçük harf duyarsız)
        if (!string.IsNullOrEmpty(reservation.GuestEmail)
            && string.Equals(reservation.GuestEmail.Trim(), input, StringComparison.OrdinalIgnoreCase))
            return reservation.GuestAccessToken;

        // Telefon eşleşmesi — biçim farkları yok sayılır, son 10 hane karşılaştırılır.
        var inputDigits = new string(input.Where(char.IsDigit).ToArray());
        var phoneDigits = new string((reservation.GuestPhone ?? "").Where(char.IsDigit).ToArray());
        if (inputDigits.Length >= 10 && phoneDigits.Length >= 10 && inputDigits[^10..] == phoneDigits[^10..])
            return reservation.GuestAccessToken;

        return null;
    }

    public async Task<(bool Success, string ResultCode)> RequestCancellationAsync(string? accessToken, string? guestMessage)
    {
        var members = await LoadMembersAsync(accessToken, track: true);
        if (members.Count == 0)
            return (false, "not_found");

        var reservation = members[0];
        if (reservation.Status is ReservationStatus.Cancelled or ReservationStatus.CheckedOut or ReservationStatus.NoShow
            || reservation.CheckOutDate.Date < DateTime.Today)
            return (false, "not_cancellable");

        var message = (guestMessage ?? "").Trim();
        if (message.Length > MaxMessageLength) message = message[..MaxMessageLength];

        // Heritage: ödenmemiş beklemedeki rezervasyon doğrudan iptal edilir (iade söz konusu değil, yönetici onayı katma
        // değersiz); grupta grubun tüm beklemedeki odaları. SaaS farkı: ödeme alınmış ya da ödemesi sürüyorsa
        // (ReservationExpiryGuard, süre aşımındaki koruma) doğrudan iptal yok, talep olarak yöneticiye gider.
        if (reservation.Status == ReservationStatus.Pending
            && !await ReservationExpiryGuard.IsProtectedAsync(_context, reservation, DateTime.UtcNow))
        {
            var cancelled = 0;
            foreach (var member in members.Where(m => m.Status == ReservationStatus.Pending))
            {
                // Durum kilit altında yeniden okunur: bu arada kesinleşmiş oda iptal edilmez.
                var (ok, _) = await _reservations.UpdateStatusAsync(member.Id, ReservationStatus.Cancelled,
                    ReservationStatusActor.Management, expectedCurrent: ReservationStatus.Pending);
                if (ok) cancelled++;
            }
            if (cancelled == 0)
                return (false, "changed");

            await RecordRequestAsync(members.Select(m => m.Id).ToList(), message, alreadyCancelled: true);
            _logger.LogInformation("Misafir beklemedeki rezervasyonu doğrudan iptal etti. ReservationId={ReservationId}, Oda={Count}",
                reservation.Id, cancelled);
            return (true, "cancelled_direct");
        }

        if (members.Any(m => m.CancellationRequestedAt != null))
            return (false, "already_requested");

        await RecordRequestAsync(members.Select(m => m.Id).ToList(), message, alreadyCancelled: false);
        _logger.LogInformation("Misafir iptal talebi kaydedildi. ReservationId={ReservationId}", reservation.Id);
        return (true, "cancel_requested");
    }

    // Talep kayda ve yönetici bildirimi kuyruğa aynı SaveChanges ile yazılır: e-posta gitmese de panelde görünür.
    private async Task RecordRequestAsync(List<int> ids, string message, bool alreadyCancelled)
    {
        var now = DateTime.UtcNow;
        var rows = await _context.Reservations.Where(r => ids.Contains(r.Id)).ToListAsync();
        foreach (var row in rows)
        {
            row.CancellationRequestedAt = now;
            row.CancellationRequestMessage = message.Length == 0 ? null : message;
        }
        _outbox.Enqueue(NotificationOutboxKind.GuestCancellation, $"guest-cancel:{ids[0]}:{now.Ticks}",
            new GuestCancellationPayload(ids[0], alreadyCancelled));
        await _context.SaveChangesAsync();
    }

    // ===== KUYRUK TESLİMATI =====
    // Gönderim hatası fırlatılır → kuyruk artan aralıkla yeniden dener. SMTP kapalıysa ya da alıcı yoksa yeniden
    // denemenin anlamı yok: talep zaten kayıtta.
    public async Task NotifyAdminsAsync(int reservationId, bool alreadyCancelled)
    {
        if (!await _emailService.IsEnabledAsync()) return;
        var reservation = await _context.Reservations.AsNoTracking().Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == reservationId);
        if (reservation == null) return;

        var settings = await _settings.GetAllAsync();
        var recipients = (await _mailConfiguration.GetSettingsAsync()).GetAdminEmails().ToList();
        var contactEmail = settings.GetValueOrDefault("contact_email");
        if (recipients.Count == 0 && !string.IsNullOrWhiteSpace(contactEmail))
            recipients.Add(contactEmail.Trim());
        if (recipients.Count == 0) return;

        var code = ReservationCode.FromSettings(settings, reservation.Id);
        var dates = $"{reservation.CheckInDate:dd.MM.yyyy} - {reservation.CheckOutDate:dd.MM.yyyy}";
        var subject = alreadyCancelled
            ? $"İPTAL EDİLDİ (misafir): {code} | {reservation.Room.Name} | {dates}"
            : $"İPTAL TALEBİ: {code} | {reservation.Room.Name} | {dates}";
        var note = alreadyCancelled
            ? "Rezervasyon henüz ödenmemiş (onay bekliyor) olduğu için misafirin talebiyle otomatik iptal edildi. Bu e-posta bilgilendirme amaçlıdır."
            : "Misafir, rezervasyon takip sayfasından iptal talebinde bulundu. Rezervasyon otomatik iptal edilmedi; karar sizde.";
        // Panel bağlantısı platformdaki otel adresinden (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); adres yoksa bağlantı basılmaz.
        var baseUrl = (_siteAddress == null ? null : await _siteAddress.GetBaseUrlAsync()) ?? "";

        static string E(string? v) => WebUtility.HtmlEncode(v ?? string.Empty);
        var html =
            $"<h2 style=\"color:#c0392b\">{(alreadyCancelled ? "Misafir rezervasyonunu iptal etti" : "Misafir iptal talebi")}</h2>" +
            $"<p>{E(note)}</p>" +
            $"<p><strong>Rezervasyon:</strong> {E(code)}<br/>" +
            $"<strong>Misafir:</strong> {E(reservation.GuestName)}<br/>" +
            $"<strong>Telefon:</strong> {E(reservation.GuestPhone ?? "-")}<br/>" +
            $"<strong>E-posta:</strong> {E(reservation.GuestEmail ?? "-")}<br/>" +
            $"<strong>Oda:</strong> {E(reservation.Room.Name)} ({E(reservation.Room.RoomCode)})<br/>" +
            $"<strong>Tarihler:</strong> {E(dates)}<br/>" +
            $"<strong>Toplam / Ödenen:</strong> ₺{MoneyFormat.N2(reservation.TotalPrice)} / ₺{MoneyFormat.N2(reservation.PaidAmount)}</p>" +
            (string.IsNullOrEmpty(reservation.CancellationRequestMessage) ? "" :
                $"<p><strong>Misafir mesajı:</strong></p><p style=\"white-space:pre-wrap\">{E(reservation.CancellationRequestMessage)}</p>") +
            (baseUrl.Length == 0 ? "" :
                $"<p><a href=\"{E(baseUrl)}/Admin/ReservationManagement/Detail/{reservation.Id}\">Rezervasyonu panelde aç</a></p>");

        foreach (var to in recipients)
        {
            var result = await _emailService.SendEmailAsync(to, to, subject, html);
            if (!result.Success)
                throw new InvalidOperationException("Guest cancellation notification delivery failed.");
        }
    }
}

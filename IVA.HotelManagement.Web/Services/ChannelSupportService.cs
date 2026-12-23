using System.Net;
using System.Net.Mail;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

/// <summary>Owner-facing projection and durable support request. The only Channex API call is the cached, read-only
/// connected-channel list (<see cref="ChannexConnectedSites"/>); every other value is local.</summary>
public sealed class ChannelSupportService(ApplicationDbContext db, IConfiguration configuration,
    NotificationOutboxService outbox, IEmailService email, ChannexConnectedSites connectedSites) : IChannelSupportNotifier
{
    public bool Available => MailAddress.TryCreate(configuration["Platform:SupportEmail"], out var address)
        && address.Address == configuration["Platform:SupportEmail"]?.Trim();

    public static bool Actionable(string type) =>
        type is "overbooking" or "import_conflict" or "booking_modification" or "cancellation_review";

    public async Task EnrichAsync(ChannexOperationsViewModel model, CancellationToken ct, bool overviewOnly = false)
    {
        model.SupportAvailable = Available;
        model.ConnectionProblem = model.PlatformStatusDetail != null || model.Error != null;
        model.SupportRequestedRecently = await db.NotificationOutbox.AsNoTracking()
            .AnyAsync(n => n.Kind == NotificationOutboxKind.ChannelSupport && n.CreatedAt >= DateTime.UtcNow.AddHours(-24), ct);
        if (overviewOnly) return;
        var propertyId = Guid.TryParse(model.PropertyId, out var property) ? property.ToString("D") : model.PropertyId;
        var baseUrl = ChannexStagingClient.BaseUrlFor(model.Environment);
        var connectionIds = db.ChannelConnections.Where(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode
            && c.ApiBaseUrl == baseUrl && c.Properties.Any(p => p.ExternalPropertyId == propertyId)).Select(c => c.Id);
        var revisions = db.ChannelBookingRevisions.AsNoTracking().Where(r => connectionIds.Contains(r.ChannelConnectionId));
        // Limit after selecting the latest revision per PMS booking; a busy booking must not hide older bookings.
        var latestIds = revisions.Where(r => r.ReservationId != null).GroupBy(r => r.ReservationId)
            .Select(g => g.Max(r => r.Id));
        var recent = await revisions.Where(r => latestIds.Contains(r.Id)).OrderByDescending(r => r.ReceivedAt)
            .ThenByDescending(r => r.Id).Take(10).ToListAsync(ct);
        var ids = recent.Select(r => r.ReservationId!.Value).ToList();
        var reservations = await db.Reservations.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        model.RecentBookings = recent.Where(r => r.ReservationId != null && reservations.ContainsKey(r.ReservationId.Value))
            .GroupBy(r => r.ReservationId!.Value).Select(g => g.OrderByDescending(r => r.Id).First())
            .OrderByDescending(r => r.ReceivedAt).Take(10).Select(r => {
                var reservation = reservations[r.ReservationId!.Value];
                return new ChannelOwnerBooking(reservation.Id, ChannelSiteNames.Booking(r.OtaChannel), string.IsNullOrWhiteSpace(reservation.GuestName)
                    ? r.OtaReservationCode ?? "Kanal rezervasyonu" : reservation.GuestName,
                    reservation.CheckInDate, reservation.CheckOutDate, r.Status switch {
                        ChannelBookingRevisionStatus.Modified => "Değişti",
                        ChannelBookingRevisionStatus.Cancelled => "İptal edildi", _ => "Yeni" });
            }).ToList();
        var channels = await revisions.Select(r => r.OtaChannel).Distinct().ToListAsync(ct);
        // Channex'teki etkin kanallar ∪ rezervasyonlardan gelen bilinen siteler. Channex okunamazsa (hata, zaman aşımı,
        // kurulum eksik) yalnız rezervasyon listesi kalır. CRS/test/boş ve tanınmayan rezervasyon kodları site sayılmaz.
        var remote = model.Configured ? await connectedSites.ReadAsync(ct) : null;
        model.ConnectedSites = ChannelSiteNames.Order((remote ?? []).Concat(channels.Select(ChannelSiteNames.KnownSite)));
        model.OwnerIssues = model.Issues.Where(i => Actionable(i.IssueType)).Select(i => new ChannelOwnerIssue(i.Id,
            i.ExternalReference != null && model.ReservationByReference.TryGetValue(i.ExternalReference, out var id) ? id : null,
            i.IssueType is "overbooking" or "import_conflict"
                ? "Rezervasyonlar çakışıyor. Misafiri başka odaya taşıyın ya da rezervasyon sitesiyle çözün."
                : i.IssueType == "cancellation_review" ? "İptal isteğini kontrol edin."
                : "Rezervasyondaki değişikliği kontrol edin.")).ToList();
    }

    public async Task<string> RequestAsync(ChannexOperationsViewModel model, string? note, CancellationToken ct)
    {
        if (!Available) return "Destek için IVA yöneticinizle iletişime geçin.";
        note ??= "";
        if (note.Length > 500) return "Not en fazla 500 karakter olabilir.";
        note = note.Trim();
        await using var gate = new ChannexDatabaseLock(db);
        try
        {
            if (db.Database.IsNpgsql()) await gate.AcquireAsync(ct);
            if (await db.NotificationOutbox.AnyAsync(n => n.Kind == NotificationOutboxKind.ChannelSupport
                && n.CreatedAt > DateTime.UtcNow.AddMinutes(-10), ct))
                return "Destek isteğiniz alındı. Yeni bir istek için 10 dakika bekleyin.";
            var tenant = await db.Tenants.AsNoTracking().Include(t => t.Domains).SingleAsync(t => t.Id == db.CurrentTenantId, ct);
            outbox.Enqueue(NotificationOutboxKind.ChannelSupport, "channel-support:" + Guid.NewGuid().ToString("N"),
                new ChannelSupportMail(tenant.Name, tenant.Domains.FirstOrDefault()?.Host ?? "Adres tanımlı değil",
                    model.OwnerSummary, note));
            await db.SaveChangesAsync(ct);
            return "Destek ekibine iletildi.";
        }
        catch (ChannexStagingException ex) when (ex.IsLockBusy)
        {
            return "Sistem şu an meşgul. Destek isteğini birkaç saniye sonra tekrar gönderin.";
        }
    }

    public async Task NotifyAsync(ChannelSupportMail message)
    {
        if (!Available) throw new InvalidOperationException("Kanal destek adresi tanımlı değil.");
        static string E(string value) => WebUtility.HtmlEncode(value);
        var body = "<p>Kanal desteği istendi.</p><p>Otel: " + E(message.Hotel) + "<br>Alan adı: " + E(message.Domain)
            + "<br>Durum: " + E(message.Summary) + "</p><p>Not: " + E(message.Note) + "</p>";
        var result = await email.SendEmailAsync(configuration["Platform:SupportEmail"]!.Trim(), "IVA Destek", "Kanal desteği istendi", body);
        if (!result.Success) throw new InvalidOperationException("Kanal destek e-postası gönderilemedi.");
    }
}

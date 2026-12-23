using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage KbsIntegrationService: konaklayan başına KBS giriş/çıkış/güncelleme, toplu işlem ve otomatik bildirim. Ön koşul
/// reddi toplu işlemde "atlandı" sayılır; giriş/çıkış durum kilidiyle (koşullu güncelleme, 2 dk sonra bayat sayılır) aynı anda iki
/// bildirim gönderilmez; her deneme <see cref="KbsNotificationLog"/>'a yazılır.
/// SaaS farkları: bağlantı bilgileri otelin şifreli kaydından (<see cref="IKbsSettingsStore"/>); giriş/çıkış saati otelin saat
/// diliminde; giriş bildirimi rezervasyonu yalnız Beklemede/Onaylandı iken "Giriş Yapıldı"ya çeker (iptal/çıkış yapılmışa dokunmaz).
/// </summary>
public sealed class KbsIntegrationService : IKbsIntegrationService
{
    /// <summary>Toplu işlemde "atlandı" ile gerçek hatayı ayıran iç kod.</summary>
    public const int SkipCode = -1;
    public const int GuestNameMissingCode = -2;

    private readonly ApplicationDbContext _context;
    private readonly ISensitiveDataProtector _protector;
    private readonly IKbsSettingsStore _settings;
    private readonly IKbsSoapClient _client;
    private readonly ILogger<KbsIntegrationService> _logger;
    private readonly ITenantContext? _tenant;

    public KbsIntegrationService(ApplicationDbContext context, ISensitiveDataProtector protector, IKbsSettingsStore settings,
        IKbsSoapClient client, ILogger<KbsIntegrationService>? logger = null, ITenantContext? tenant = null)
    {
        _context = context;
        _protector = protector;
        _settings = settings;
        _client = client;
        _logger = logger ?? NullLogger<KbsIntegrationService>.Instance;
        _tenant = tenant;
    }

    public Task<KbsServiceResult> SendEntryAsync(int reservationGuestId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(reservationGuestId, KbsOperation.Entry, cancellationToken);

    public Task<KbsServiceResult> SendExitAsync(int reservationGuestId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(reservationGuestId, KbsOperation.Exit, cancellationToken);

    public Task<KbsServiceResult> SendUpdateAsync(int reservationGuestId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(reservationGuestId, KbsOperation.Update, cancellationToken);

    public async Task<KbsBulkResult?> AutoNotifyOnStatusAsync(int reservationId, KbsOperation operation,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settings.GetAsync(cancellationToken);
        if (!settings.IsReady || operation == KbsOperation.Update) return null;
        if (operation == KbsOperation.Entry && !settings.AutoNotify) return null;
        if (!await _context.ReservationGuests.AnyAsync(g => g.ReservationId == reservationId, cancellationToken)) return null;
        return await SendBulkAsync(reservationId, operation, cancellationToken);
    }

    public async Task<KbsBulkResult> SendBulkAsync(int reservationId, KbsOperation operation, CancellationToken cancellationToken = default)
    {
        var guestIds = await _context.ReservationGuests
            .Where(g => g.ReservationId == reservationId)
            .OrderBy(g => g.Id)
            .Select(g => g.Id)
            .ToListAsync(cancellationToken);

        int succeeded = 0, skipped = 0, failed = 0;
        string? firstError = null;
        foreach (var id in guestIds)
        {
            var result = await ExecuteAsync(id, operation, cancellationToken);
            if (result.Success) succeeded++;
            else if (result.ErrorCode == SkipCode) skipped++;
            else
            {
                failed++;
                firstError ??= result.Message;
            }
        }
        return new KbsBulkResult(guestIds.Count, succeeded, skipped, failed, firstError);
    }

    private async Task<KbsServiceResult> ExecuteAsync(int guestId, KbsOperation operation, CancellationToken cancellationToken)
    {
        var guest = await _context.ReservationGuests
            .Include(g => g.Reservation).ThenInclude(r => r.Room)
            .FirstOrDefaultAsync(g => g.Id == guestId, cancellationToken);
        if (guest == null)
            return new(false, null, "Konaklayan bulunamadı.");

        // A6b-13: yalnız eski yabancı adsız kayıt; T.C. kimlikte ad MERNİS'ten gelir.
        if (guest.DocumentType != GuestDocumentType.TurkishIdentity
            && (string.IsNullOrWhiteSpace(guest.FirstName) || string.IsNullOrWhiteSpace(guest.LastName)))
            return new(false, GuestNameMissingCode, "KBS_GUEST_NAME_MISSING");

        // ===== Ön koşullar — uygun olmayan durum SkipCode ile döner (toplu işlemde atlanır) =====
        switch (operation)
        {
            case KbsOperation.Entry:
                // Yalnız aktif konaklama atlanır; çıkışı yapılmış misafir yeniden giriş yapabilir.
                if (guest.KbsEntryAt != null && guest.KbsExitAt == null)
                    return new(false, SkipCode, "Bu konaklayanın KBS girişi zaten aktif (çıkışı yapılmamış).");
                break;
            case KbsOperation.Exit:
                if (guest.KbsExitAt != null)
                    return new(false, SkipCode, "Bu konaklayanın KBS çıkış bildirimi zaten yapılmış.");
                if (guest.KbsEntryAt == null)
                    return new(false, SkipCode, "KBS çıkışı için önce başarılı bir KBS giriş bildirimi gerekir.");
                break;
            case KbsOperation.Update:
                if (guest.KbsEntryAt == null)
                    return new(false, SkipCode, "Güncelleme için önce başarılı bir KBS giriş bildirimi gerekir.");
                break;
        }

        var settings = await _settings.GetAsync(cancellationToken);
        var configError = ConfigurationError(settings);
        if (configError != null)
            return new(false, null, configError);

        // ===== Durum kilidi — giriş/çıkış durumu değiştirir; güncelleme değiştirmez =====
        var staleBefore = DateTime.UtcNow.AddMinutes(-2);
        if (operation != KbsOperation.Update)
        {
            var acquired = operation == KbsOperation.Entry
                ? await _context.ReservationGuests
                    .Where(g => g.Id == guestId
                        && (g.KbsStatus == KbsNotificationStatus.NotSent
                            || g.KbsStatus == KbsNotificationStatus.Error
                            || g.KbsStatus == KbsNotificationStatus.ExitSent
                            || (g.KbsStatus == KbsNotificationStatus.EntryPending && g.UpdatedAt < staleBefore)))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(g => g.KbsStatus, KbsNotificationStatus.EntryPending)
                        .SetProperty(g => g.UpdatedAt, DateTime.UtcNow), cancellationToken)
                : await _context.ReservationGuests
                    .Where(g => g.Id == guestId
                        && g.KbsEntryAt != null
                        && (g.KbsStatus == KbsNotificationStatus.EntrySent
                            || (g.KbsStatus == KbsNotificationStatus.ExitPending && g.UpdatedAt < staleBefore)))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(g => g.KbsStatus, KbsNotificationStatus.ExitPending)
                        .SetProperty(g => g.UpdatedAt, DateTime.UtcNow), cancellationToken);
            if (acquired != 1)
                return new(false, null, "Bu konaklayan için başka bir KBS işlemi devam ediyor veya durum değişmiş.");
            guest.KbsStatus = operation == KbsOperation.Entry ? KbsNotificationStatus.EntryPending : KbsNotificationStatus.ExitPending;
        }

        var identity = long.Parse(settings.AuthorizedIdentity);
        var facility = long.Parse(settings.FacilityCode);
        var now = HotelNow();
        KbsServiceResult result;
        try
        {
            var document = _protector.Unprotect(ReservationGuestService.DocumentPurpose, guest.DocumentNumberEncrypted);
            var room = guest.Reservation.Room.RoomCode;
            result = operation switch
            {
                KbsOperation.Entry => await _client.SendEntryAsync(identity, facility, settings.Password, guest, document, room, now, cancellationToken),
                KbsOperation.Exit => await _client.SendExitAsync(identity, facility, settings.Password, guest, document, now, cancellationToken),
                _ => await _client.SendUpdateAsync(identity, facility, settings.Password, guest, document, room,
                    guest.KbsEntryAt is { } entered ? ToHotelTime(entered) : now, cancellationToken)
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result = new(false, null, "KBS bağlantısı zaman aşımına uğradı.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "KBS servis bağlantısı başarısız. GuestId={GuestId}, Operation={Operation}", guestId, operation);
            result = new(false, null, "KBS servisine bağlanılamadı.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "KBS işlemi beklenmeyen hata verdi. GuestId={GuestId}, Operation={Operation}", guestId, operation);
            result = new(false, null, "KBS işlemi sırasında beklenmeyen bir hata oluştu.");
        }

        guest.KbsLastErrorCode = result.ErrorCode;
        guest.KbsLastMessage = result.Message[..Math.Min(500, result.Message.Length)];
        guest.UpdatedAt = DateTime.UtcNow;

        if (operation == KbsOperation.Update)
        {
            // Güncelleme giriş/çıkış durumunu değiştirmez.
        }
        else if (result.Success)
        {
            if (operation == KbsOperation.Entry)
            {
                guest.KbsStatus = KbsNotificationStatus.EntrySent;
                guest.KbsEntryAt = DateTime.UtcNow;
                guest.KbsExitAt = null;   // yeniden giriş: aktif konaklama
                // Heritage: giriş bildirimi rezervasyonu "Giriş Yapıldı"ya çeker.
                if (guest.Reservation.Status is ReservationStatus.Pending or ReservationStatus.Confirmed)
                    guest.Reservation.Status = ReservationStatus.CheckedIn;
            }
            else
            {
                guest.KbsStatus = KbsNotificationStatus.ExitSent;
                guest.KbsExitAt = DateTime.UtcNow;
            }
        }
        else if (operation == KbsOperation.Entry)
        {
            // Yeniden giriş denemesi başarısızsa durum çıkışta kalır; ilk denemeyse hata.
            guest.KbsStatus = guest.KbsExitAt != null ? KbsNotificationStatus.ExitSent : KbsNotificationStatus.Error;
        }
        else
        {
            // Çıkış başarısız: başarılı giriş bilgisi korunur, yeniden denenebilir.
            guest.KbsStatus = KbsNotificationStatus.EntrySent;
        }

        // ExecuteUpdate takip edilen varlığın ilk değerini yenilemez; sonuç durumu açıkça yazılır.
        if (operation != KbsOperation.Update)
            _context.Entry(guest).Property(g => g.KbsStatus).IsModified = true;

        _context.KbsNotificationLogs.Add(new KbsNotificationLog
        {
            ReservationGuestId = guest.Id,
            Operation = operation.ToString(),
            Success = result.Success,
            ErrorCode = result.ErrorCode,
            Message = guest.KbsLastMessage,
            CompletedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync(cancellationToken);
        return result;
    }

    internal static string? ConfigurationError(KbsSettings settings)
    {
        if (settings.Unreadable)
            return "KBS bağlantı bilgileri okunamadı; Tesis ve Yönetim → Entegrasyonlar ve Paketim'den yeniden kaydedin.";
        if (!settings.Enabled)
            return "KBS entegrasyonu Entegrasyonlar ve Paketim ekranından etkinleştirilmemiş.";
        if (settings.AuthorizedIdentity.Length != 11 || !settings.AuthorizedIdentity.All(char.IsAsciiDigit))
            return "KBS yetkili T.C. kimlik numarası yapılandırılmamış.";
        if (settings.FacilityCode.Length != 6 || !settings.FacilityCode.All(char.IsAsciiDigit))
            return "KBS tesis kodu yapılandırılmamış.";
        if (string.IsNullOrWhiteSpace(settings.Password))
            return "KBS web servis şifresi yapılandırılmamış.";
        return null;
    }

    private string? TimeZoneId => _tenant?.IsResolved == true ? _tenant.Tenant.TimeZoneId : null;
    private DateTime HotelNow() => TenantTimeZone.NowIn(TimeZoneId);
    private DateTime ToHotelTime(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TenantTimeZone.Resolve(TimeZoneId));
}

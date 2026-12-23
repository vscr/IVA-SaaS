using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage ReservationGuestService (KBS konaklayanları). Belge numarası otel bazlı şifreli, parmak izi otelin HMAC
/// anahtarıyla (<see cref="ISensitiveDataProtector"/>). Otel ayrımı DbContext'in tenant filtresiyle gelir.
/// Kurallar Heritage ile aynı: yabancıda ad/soyad, T.C./yabancı kimlik 11 hane, pasaportta ülke + doğum tarihi zorunlu;
/// aynı rezervasyonda aynı belge bir kez; en fazla kişi sayısı + 3; KBS'de aktif kaydı olan konaklayan silinemez.
/// </summary>
public sealed class ReservationGuestService : IReservationGuestService
{
    public const string DocumentPurpose = "kbs:guest-document:v1";
    public const int ExtraGuestAllowance = 3;
    private const string ProtectorMissing = "Konaklayan kimlik bilgileri otel bağlamı olmadan kaydedilemez.";

    private readonly ApplicationDbContext _context;
    private readonly ISensitiveDataProtector _protector;

    public ReservationGuestService(ApplicationDbContext context, ISensitiveDataProtector protector)
    {
        _context = context;
        _protector = protector;
    }

    public async Task<IReadOnlyList<ReservationGuestDto>> GetByReservationAsync(int reservationId) =>
        await _context.ReservationGuests
            .AsNoTracking()
            .Where(g => g.ReservationId == reservationId)
            .OrderBy(g => g.Id)
            .Select(g => new ReservationGuestDto
            {
                Id = g.Id,
                ReservationId = g.ReservationId,
                FirstName = g.FirstName,
                LastName = g.LastName,
                DocumentType = g.DocumentType,
                MaskedDocumentNumber = "•••• " + g.DocumentLastFour,
                CountryCode = g.CountryCode,
                BirthDate = g.BirthDate,
                Phone = g.Phone,
                VehiclePlate = g.VehiclePlate,
                KbsStatus = g.KbsStatus,
                KbsEntryAt = g.KbsEntryAt,
                KbsExitAt = g.KbsExitAt,
                KbsLastErrorCode = g.KbsLastErrorCode,
                KbsLastMessage = g.KbsLastMessage,
                // Son giriş/çıkış denemesinin sonucu (Update kayıtları hariç).
                LastKbsOperation = g.KbsLogs
                    .Where(l => l.Operation == "Entry" || l.Operation == "Exit")
                    .OrderByDescending(l => l.Id)
                    .Select(l => l.Operation)
                    .FirstOrDefault(),
                LastKbsSuccess = g.KbsLogs
                    .Where(l => l.Operation == "Entry" || l.Operation == "Exit")
                    .OrderByDescending(l => l.Id)
                    .Select(l => (bool?)l.Success)
                    .FirstOrDefault()
            })
            .ToListAsync();

    public async Task<(bool Success, string? Error)> AddAsync(ReservationGuestInputDto dto)
    {
        if (!_protector.IsConfigured)
            return (false, ProtectorMissing);

        var reservation = await _context.Reservations.FirstOrDefaultAsync(r => r.Id == dto.ReservationId);
        if (reservation == null)
            return (false, "Rezervasyon bulunamadı.");

        var error = ValidateCommon(dto);
        if (error != null) return (false, error);

        var document = NormalizeDocument(dto.DocumentNumber);
        error = ValidateDocument(dto.DocumentType, document);
        if (error != null) return (false, error);

        var fingerprint = await _protector.FingerprintAsync(DocumentPurpose, document);
        if (await _context.ReservationGuests.AnyAsync(g =>
                g.ReservationId == dto.ReservationId && g.DocumentFingerprint == fingerprint))
            return (false, "Bu kimlik/belge rezervasyona zaten eklenmiş.");

        // Sınır: rezervasyon kişi sayısı + 3 (bazen ekstra konaklayan olabiliyor).
        var guestLimit = reservation.GuestCount + ExtraGuestAllowance;
        if (await _context.ReservationGuests.CountAsync(g => g.ReservationId == dto.ReservationId) >= guestLimit)
            return (false, $"Konaklayan sayısı sınırı ({guestLimit}) aşılamaz.");

        var guest = new ReservationGuest
        {
            ReservationId = dto.ReservationId,
            DocumentType = dto.DocumentType,
            DocumentNumberEncrypted = _protector.Protect(DocumentPurpose, document),
            DocumentFingerprint = fingerprint,
            DocumentLastFour = LastFour(document)
        };
        Apply(guest, dto);

        _context.ReservationGuests.Add(guest);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(int guestId, ReservationGuestInputDto dto)
    {
        if (!_protector.IsConfigured)
            return (false, ProtectorMissing);

        var guest = await _context.ReservationGuests.FirstOrDefaultAsync(g => g.Id == guestId);
        if (guest == null)
            return (false, "Konaklayan bulunamadı.");

        var error = ValidateCommon(dto);
        if (error != null) return (false, error);

        // Belge no girildiyse yeniden doğrula + şifrele; boşsa mevcut belge korunur.
        string? newDocument = null;
        string? newFingerprint = null;
        if (!string.IsNullOrWhiteSpace(dto.DocumentNumber))
        {
            newDocument = NormalizeDocument(dto.DocumentNumber);
            error = ValidateDocument(dto.DocumentType, newDocument);
            if (error != null) return (false, error);

            newFingerprint = await _protector.FingerprintAsync(DocumentPurpose, newDocument);
            if (await _context.ReservationGuests.AnyAsync(g =>
                    g.ReservationId == guest.ReservationId && g.Id != guestId && g.DocumentFingerprint == newFingerprint))
                return (false, "Bu kimlik/belge rezervasyona zaten eklenmiş.");
        }

        guest.DocumentType = dto.DocumentType;
        Apply(guest, dto);
        if (newDocument is not null)
        {
            guest.DocumentNumberEncrypted = _protector.Protect(DocumentPurpose, newDocument);
            guest.DocumentFingerprint = newFingerprint!;
            guest.DocumentLastFour = LastFour(newDocument);
        }

        guest.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int guestId)
    {
        var guest = await _context.ReservationGuests.AsNoTracking().FirstOrDefaultAsync(g => g.Id == guestId);
        if (guest == null)
            return (false, "Konaklayan bulunamadı.");

        // Yalnızca KBS'de hâlâ aktif kaydı olan (giriş bildirilmiş, çıkış yapılmamış) konaklayan korunur.
        if (guest.KbsEntryAt != null && guest.KbsExitAt == null)
            return (false, "KBS girişi yapılmış konaklayan silinemez. Önce KBS çıkışı bildirin.");

        await _context.KbsNotificationLogs.Where(l => l.ReservationGuestId == guestId).ExecuteDeleteAsync();
        await _context.ReservationGuests.Where(g => g.Id == guestId).ExecuteDeleteAsync();
        return (true, null);
    }

    public async Task<List<ReservationListDto>> GetDailyAsync(DateTime day)
    {
        var start = day.Date;
        var next = start.AddDays(1);
        var rows = await _context.Reservations.AsNoTracking()
            .Where(r => r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow && r.CheckInDate < next && r.CheckOutDate >= start)
            .OrderBy(r => r.Room.RoomCode).ThenBy(r => r.CheckInDate)
            .Select(r => new ReservationListDto
            {
                Id = r.Id,
                GuestName = r.GuestName,
                GuestPhone = r.GuestPhone,
                GuestCount = r.GuestCount,
                ChildCount = r.ChildCount,
                RoomName = r.Room.Name,
                RoomCode = r.Room.RoomCode,
                CheckInDate = r.CheckInDate,
                CheckOutDate = r.CheckOutDate,
                StatusRaw = r.Status.ToString()
            })
            .ToListAsync();
        foreach (var row in rows)
        {
            row.NightCount = (row.CheckOutDate.Date - row.CheckInDate.Date).Days;
            row.Status = StatusText(row.StatusRaw);
        }
        return rows;
    }

    public async Task<Dictionary<int, (GuestDocumentType Type, string Number)>> GetIdentityNumbersAsync(
        IReadOnlyCollection<int> reservationIds)
    {
        if (reservationIds.Count == 0) return [];
        var rows = await _context.Reservations.AsNoTracking()
            .Where(r => reservationIds.Contains(r.Id) && r.PassportNumber != null && r.PassportNumber != "")
            .Select(r => new { r.Id, r.PassportNumber, r.IdentityDocumentType })
            .ToListAsync();
        var result = new Dictionary<int, (GuestDocumentType Type, string Number)>();
        foreach (var r in rows)
        {
            // Şifreli (Heritage PassportProtection); çözülemeyen değer önden doldurulmaz.
            var number = PassportProtection.Reveal(_protector, r.PassportNumber)?.Trim();
            if (string.IsNullOrEmpty(number)) continue;
            result[r.Id] = (r.IdentityDocumentType ?? (GuestIdentity.Infer(number) == GuestIdentity.TurkishIdentity
                ? GuestDocumentType.TurkishIdentity
                : GuestDocumentType.Passport), number);
        }
        return result;
    }

    private static string? ValidateCommon(ReservationGuestInputDto dto)
    {
        if (!Enum.IsDefined(dto.DocumentType))
            return "Belge türü geçersiz.";
        // Ad/soyad yalnızca yabancı için zorunlu; Türk kimlikte KBS adı MERNİS'ten çeker.
        if (dto.DocumentType != GuestDocumentType.TurkishIdentity
            && (string.IsNullOrWhiteSpace(dto.FirstName) || string.IsNullOrWhiteSpace(dto.LastName)))
            return "Konaklayanın adı ve soyadı zorunludur.";
        if (dto.DocumentType == GuestDocumentType.Passport)
        {
            if (string.IsNullOrWhiteSpace(dto.CountryCode))
                return "Pasaportlu yabancı misafir için ülke zorunludur.";
            if (!KbsCountries.IsValidCode(dto.CountryCode.Trim().ToUpperInvariant()))
                return "Ülke listeden seçilmelidir.";
            if (!dto.BirthDate.HasValue)
                return "Pasaportlu yabancı misafir için doğum tarihi zorunludur.";
        }
        if (dto.BirthDate is { } birth && (birth.Date > DateTime.Today || birth.Year < 1900))
            return "Doğum tarihi geçersiz.";
        return null;
    }

    private static string? ValidateDocument(GuestDocumentType type, string document)
    {
        if (type is GuestDocumentType.TurkishIdentity or GuestDocumentType.ForeignIdentity)
            return document.Length == 11 && document.All(char.IsAsciiDigit) ? null : "T.C./Yabancı Kimlik Numarası 11 rakam olmalıdır.";
        return document.Length is >= GuestIdentity.PassportMinLength and <= GuestIdentity.MaxLength
            ? null
            : "Geçerli bir pasaport/belge numarası girin.";
    }

    private static void Apply(ReservationGuest guest, ReservationGuestInputDto dto)
    {
        guest.FirstName = Clip(dto.FirstName, 80) ?? string.Empty;
        guest.LastName = Clip(dto.LastName, 80) ?? string.Empty;
        guest.CountryCode = dto.DocumentType == GuestDocumentType.TurkishIdentity
            ? "TURKIYE"
            : Clip(dto.CountryCode, 80)?.ToUpperInvariant();
        guest.BirthDate = dto.BirthDate?.Date;
        guest.Phone = Clip(dto.Phone, 20);
        guest.VehiclePlate = Clip(dto.VehiclePlate, 20)?.ToUpperInvariant();
    }

    private static string LastFour(string document) => document[^Math.Min(4, document.Length)..];

    internal static string NormalizeDocument(string? value) =>
        new((value ?? string.Empty).Trim().Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static string StatusText(string raw) => raw switch
    {
        nameof(ReservationStatus.Pending) => "Beklemede",
        nameof(ReservationStatus.Confirmed) => "Onaylandı",
        nameof(ReservationStatus.CheckedIn) => "Giriş Yapıldı",
        nameof(ReservationStatus.CheckedOut) => "Çıkış Yapıldı",
        _ => raw
    };
}

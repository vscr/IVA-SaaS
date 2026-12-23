using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage misafir profili (Faz 6.8b). Ayrı misafir kaydı yoktur: rezervasyonlar <see cref="GuestKey"/> ile gruplanır
/// (acente rezervasyonları hariç). Not ve kara liste <see cref="GuestProfile"/> satırında, anahtar başına. Anahtar telefon
/// normalleştirmesiyle C# tarafında hesaplandığı için eşleştirme bellekte yapılır (önce yalnız kimlik/telefon/e-posta okunur,
/// eşleşen kayıtlar ayrıca yüklenir). Otel ayrımı DbContext'in tenant filtresiyle gelir.
/// SaaS farkları: hedefte "Gelmedi" durumu ve kişisel veri silme (KVKK saklama süresi) yok; kaynak adları Tanım Listeleri'nden.
/// </summary>
public class GuestProfileService : IGuestProfileService
{
    public const int NoteMaxLength = 1000;

    private readonly ApplicationDbContext _context;
    private readonly ILookupService _lookups;

    public GuestProfileService(ApplicationDbContext context, ILookupService? lookups = null)
    {
        _context = context;
        _lookups = lookups ?? new LookupService(context);
    }

    private sealed record Row(int Id, string GuestName, string? GuestPhone, string? GuestEmail, DateTime CheckInDate,
        DateTime CheckOutDate, ReservationStatus Status, decimal TotalPrice, decimal PaidAmount);

    /// <summary>Profil kapsamındaki rezervasyonlar: acente dışı.</summary>
    private IQueryable<Reservation> InScope() => _context.Reservations.AsNoTracking()
        .Where(r => r.AgencyId == null && r.Source != ReservationSources.Agency);

    private async Task<List<Row>> LoadRowsAsync() => await InScope()
        .Select(r => new Row(r.Id, r.GuestName, r.GuestPhone, r.GuestEmail, r.CheckInDate, r.CheckOutDate, r.Status,
            r.TotalPrice, r.PaidAmount))
        .ToListAsync();

    private async Task<List<int>> IdsForKeyAsync(string key) => (await InScope()
            .Select(r => new { r.Id, r.GuestPhone, r.GuestEmail })
            .ToListAsync())
        .Where(r => GuestKey.Of(r.GuestPhone, r.GuestEmail) == key)
        .Select(r => r.Id)
        .ToList();

    private static bool HoldsRoom(ReservationStatus status) => ReservationStatusRules.HoldsRoom(status);

    /// <summary>İptal ve Gelmedi için yalnız alınan tutar gelir sayılır.</summary>
    private static decimal Revenue(Row r) => ReservationStatusRules.Revenue(r.Status, r.TotalPrice, r.PaidAmount);

    // Aynı giriş günü (çok odalı grup) tek konaklama; geceler aynı tarih çifti için bir kez sayılır.
    private static int StayCount(IEnumerable<Row> rows) =>
        rows.Where(r => HoldsRoom(r.Status)).Select(r => r.CheckInDate.Date).Distinct().Count();

    private static int Nights(IEnumerable<Row> rows) =>
        rows.Where(r => HoldsRoom(r.Status))
            .Select(r => (In: r.CheckInDate.Date, Out: r.CheckOutDate.Date)).Distinct()
            .Sum(x => Math.Max((x.Out - x.In).Days, 0));

    public async Task<PagedResult<GuestListItemDto>> ListAsync(GuestListQuery query)
    {
        var today = DateTime.Today;
        var profiles = await _context.GuestProfiles.AsNoTracking().ToDictionaryAsync(p => p.Key);
        var guests = (await LoadRowsAsync())
            .Select(r => (Key: GuestKey.Of(r.GuestPhone, r.GuestEmail), Row: r))
            .Where(x => x.Key != null)
            .GroupBy(x => x.Key!, x => x.Row)
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.CheckInDate).ThenByDescending(r => r.Id).First();
                var holding = g.Where(r => HoldsRoom(r.Status)).ToList();
                profiles.TryGetValue(g.Key, out var profile);
                return new GuestListItemDto
                {
                    ReservationId = latest.Id,
                    GuestName = latest.GuestName,
                    GuestPhone = g.Select(r => r.GuestPhone).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)),
                    GuestEmail = g.Select(r => r.GuestEmail).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)),
                    StayCount = StayCount(g),
                    Nights = Nights(g),
                    Revenue = g.Sum(Revenue),
                    LastStay = holding.Where(r => r.CheckInDate.Date <= today).Select(r => (DateTime?)r.CheckInDate.Date).Max(),
                    NextStay = holding.Where(r => r.CheckInDate.Date > today).Select(r => (DateTime?)r.CheckInDate.Date).Min(),
                    CancelledCount = g.Count(r => r.Status == ReservationStatus.Cancelled),
                    NoShowCount = g.Count(r => r.Status == ReservationStatus.NoShow),
                    IsBlacklisted = profile?.IsBlacklisted == true,
                    HasNote = !string.IsNullOrWhiteSpace(profile?.Note),
                };
            });

        var search = query.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            var digits = new string(search.Where(char.IsDigit).ToArray());
            guests = guests.Where(g =>
                g.GuestName.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || (g.GuestEmail?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || (digits.Length >= 3 && new string((g.GuestPhone ?? "").Where(char.IsDigit).ToArray()).Contains(digits)));
        }

        guests = query.Filter switch
        {
            "returning" => guests.Where(g => g.StayCount > 1),
            "blacklist" => guests.Where(g => g.IsBlacklisted),
            "note" => guests.Where(g => g.HasNote),
            _ => guests
        };

        // Yaklaşan konaklaması olan önce (en yakın), sonra en son gelen.
        var ordered = guests
            .OrderBy(g => g.NextStay == null)
            .ThenBy(g => g.NextStay)
            .ThenByDescending(g => g.LastStay)
            .ThenBy(g => g.GuestName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var pageSize = query.PageSize is < 1 or > 100 ? 25 : query.PageSize;
        var totalPages = Math.Max(1, (int)Math.Ceiling(ordered.Count / (double)pageSize));
        var page = Math.Clamp(query.Page, 1, totalPages);
        return new PagedResult<GuestListItemDto>
        {
            Items = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            TotalCount = ordered.Count,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<GuestProfileDto?> GetByReservationAsync(int reservationId)
    {
        var self = await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.Id, r.GuestName, r.GuestPhone, r.GuestEmail, r.AgencyId, r.Source })
            .FirstOrDefaultAsync();
        if (self == null) return null;

        var dto = new GuestProfileDto
        {
            ReservationId = self.Id,
            GuestName = self.GuestName,
            GuestPhone = self.GuestPhone,
            GuestEmail = self.GuestEmail,
            IsAgency = self.AgencyId != null || self.Source == ReservationSources.Agency,
        };
        var key = GuestKey.Of(self.GuestPhone, self.GuestEmail);
        dto.HasKey = key != null;
        if (key == null || dto.IsAgency) return dto;

        var ids = await IdsForKeyAsync(key);
        var reservations = await _context.Reservations.AsNoTracking()
            .Include(r => r.Room)
            .Where(r => ids.Contains(r.Id))
            .ToListAsync();
        var rows = reservations.Select(r => new Row(r.Id, r.GuestName, r.GuestPhone, r.GuestEmail, r.CheckInDate,
            r.CheckOutDate, r.Status, r.TotalPrice, r.PaidAmount)).ToList();

        dto.StayCount = StayCount(rows);
        dto.Nights = Nights(rows);
        dto.Revenue = rows.Sum(Revenue);
        dto.Paid = rows.Sum(r => r.PaidAmount);
        dto.Balance = rows.Where(r => HoldsRoom(r.Status)).Sum(r => Math.Max(r.TotalPrice - r.PaidAmount, 0m));
        dto.CancelledCount = rows.Count(r => r.Status == ReservationStatus.Cancelled);
        dto.NoShowCount = rows.Count(r => r.Status == ReservationStatus.NoShow);
        var selfCheckIn = reservations.FirstOrDefault(r => r.Id == reservationId)?.CheckInDate.Date;
        dto.OtherStayCount = StayCount(rows.Where(r => r.CheckInDate.Date != selfCheckIn));
        var sources = await _lookups.GetNamesAsync(LookupKind.ReservationSource);
        dto.Reservations = reservations
            .OrderByDescending(r => r.CheckInDate).ThenByDescending(r => r.Id)
            .Select(r => new GuestStayDto
            {
                Id = r.Id,
                RoomCode = r.Room?.RoomCode ?? string.Empty,
                RoomName = r.Room?.Name ?? string.Empty,
                CheckInDate = r.CheckInDate,
                CheckOutDate = r.CheckOutDate,
                Nights = r.NightCount,
                StatusRaw = r.Status.ToString(),
                Status = StatusText(r.Status),
                Source = sources[r.Source],
                TotalPrice = r.TotalPrice,
                PaidAmount = r.PaidAmount,
                GuestName = r.GuestName,
            })
            .ToList();

        var profile = await _context.GuestProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key);
        if (profile != null)
        {
            dto.Note = profile.Note;
            dto.IsBlacklisted = profile.IsBlacklisted;
            dto.NoteUpdatedAt = profile.UpdatedAt ?? profile.CreatedAt;
            dto.NoteUpdatedBy = profile.UpdatedBy;
        }
        return dto;
    }

    public async Task<GuestLookupDto> LookupAsync(string? phone, string? email, int? excludeReservationId)
    {
        var key = GuestKey.Of(phone, email);
        if (key == null) return new GuestLookupDto();

        var ids = (await IdsForKeyAsync(key)).Where(id => id != excludeReservationId).ToList();
        var profile = await _context.GuestProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key);
        if (ids.Count == 0 && profile == null) return new GuestLookupDto();

        var rows = ids.Count == 0 ? [] : await _context.Reservations.AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => new Row(r.Id, r.GuestName, r.GuestPhone, r.GuestEmail, r.CheckInDate, r.CheckOutDate, r.Status,
                r.TotalPrice, r.PaidAmount))
            .ToListAsync();
        var latest = rows.OrderByDescending(r => r.CheckInDate).ThenByDescending(r => r.Id).FirstOrDefault();
        return new GuestLookupDto
        {
            Found = latest != null,
            ReservationId = latest?.Id ?? 0,
            GuestName = latest?.GuestName ?? string.Empty,
            StayCount = StayCount(rows),
            IsBlacklisted = profile?.IsBlacklisted == true,
            Note = profile?.Note,
        };
    }

    public async Task<(bool Success, string? Error)> SaveAsync(int reservationId, string? note, bool isBlacklisted, string? actor)
    {
        var self = await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.GuestPhone, r.GuestEmail, r.AgencyId, r.Source })
            .FirstOrDefaultAsync();
        if (self == null) return (false, "Rezervasyon bulunamadı.");
        if (self.AgencyId != null || self.Source == ReservationSources.Agency)
            return (false, "Acente rezervasyonlarında misafir notu tutulmaz.");
        var key = GuestKey.Of(self.GuestPhone, self.GuestEmail);
        if (key == null)
            return (false, "Telefon ya da e-posta olmadan misafir tanınamaz; önce rezervasyona telefon veya e-posta ekleyin.");

        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > NoteMaxLength)
            return (false, $"Not en fazla {NoteMaxLength} karakter olabilir.");

        var profile = await _context.GuestProfiles.FirstOrDefaultAsync(p => p.Key == key);
        if (note == null && !isBlacklisted)
        {
            if (profile != null)
            {
                _context.GuestProfiles.Remove(profile);
                await _context.SaveChangesAsync();
            }
            return (true, null);
        }

        if (profile == null)
        {
            profile = new GuestProfile { Key = key };
            _context.GuestProfiles.Add(profile);
        }
        profile.Note = note;
        profile.IsBlacklisted = isBlacklisted;
        profile.UpdatedBy = string.IsNullOrWhiteSpace(actor) ? null : actor.Length > 100 ? actor[..100] : actor;
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<HashSet<string>> BlacklistedKeysAsync() =>
        (await _context.GuestProfiles.AsNoTracking().Where(p => p.IsBlacklisted).Select(p => p.Key).ToListAsync())
        .ToHashSet(StringComparer.Ordinal);

    public Task<Dictionary<int, GuestBadge>> BadgesAsync(IEnumerable<int> reservationIds) =>
        GuestBadges.LoadAsync(_context, reservationIds);

    private static string StatusText(ReservationStatus status) => status switch
    {
        ReservationStatus.Pending => "Bekliyor",
        ReservationStatus.Confirmed => "Onaylı",
        ReservationStatus.CheckedIn => "Konaklıyor",
        ReservationStatus.CheckedOut => "Çıkış Yaptı",
        ReservationStatus.Cancelled => "İptal",
        ReservationStatus.NoShow => "Gelmedi",
        _ => "Bilinmiyor"
    };

}

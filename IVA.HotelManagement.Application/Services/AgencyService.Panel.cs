using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Acente A-a talep notu: portal yeni talebin notuna "Acente rezervasyonu: {acente} — Yapan: {kullanıcı (telefon)} — {not}"
/// yazar, düzenlemede "Acente güncellemesi — {not}". Onay kartı yapan kullanıcıyı ve acentenin notunu ayrı gösterir.
/// </summary>
public static partial class AgencyRequestNote
{
    [GeneratedRegex(@"^Acente rezervasyonu: .*? — Yapan: (?<agent>.+?)(?: — (?<note>.*))?$", RegexOptions.Singleline)]
    private static partial Regex WithAgent();

    private const string CreatedPrefix = "Acente rezervasyonu: ";
    private const string UpdatedPrefix = "Acente güncellemesi — ";

    public static (string? Agent, string? Note) Parse(string? notes, string? agencyName = null)
    {
        if (string.IsNullOrWhiteSpace(notes)) return (null, null);
        var text = notes.Trim();
        var match = WithAgent().Match(text);
        if (match.Success)
            return (match.Groups["agent"].Value.Trim(), Empty(match.Groups["note"].Value));
        if (text.StartsWith(UpdatedPrefix, StringComparison.Ordinal))
            return (null, Empty(text[UpdatedPrefix.Length..]));
        if (text.StartsWith(CreatedPrefix, StringComparison.Ordinal))
        {
            // Yapan bilgisi yok: "Acente rezervasyonu: {acente}" ya da "… {acente} — {not}".
            var rest = text[CreatedPrefix.Length..];
            if (!string.IsNullOrEmpty(agencyName) && rest.StartsWith(agencyName, StringComparison.Ordinal))
                rest = rest[agencyName.Length..];
            var split = rest.IndexOf(" — ", StringComparison.Ordinal);
            return (null, split < 0 ? null : Empty(rest[(split + 3)..]));
        }
        return (null, text);
    }

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public partial class AgencyService
{
    // ===== Acente A-a: panel sayfası =====

    public Task<(bool Success, string? Error, int? AgencyId)> CreateAsync(AgencyCreateDto dto, AgencyUserCreateDto? firstUser) =>
        Credentials<(bool, string?, int?)>(async () =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 200) return (false, "Acente adı 1–200 karakter olmalıdır.", null);
            var agency = new Agency
            {
                Name = dto.Name.Trim(),
                IsActive = dto.IsActive,
                CanCreateConfirmedReservations = dto.CanCreateConfirmedReservations,
                Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim()
            };
            if (firstUser != null)
            {
                // AddUserAsync ile aynı kurallar; acente ve kullanıcı tek SaveChanges'ta yazılır (yarım kayıt kalmaz).
                if (string.IsNullOrWhiteSpace(firstUser.Name) || firstUser.Name.Trim().Length > 200) return (false, "Kullanıcı adı 1–200 karakter olmalıdır.", null);
                if (string.IsNullOrWhiteSpace(firstUser.Phone) || firstUser.Phone.Trim().Length > 20) return (false, "Telefon numarası 1–20 karakter olmalıdır.", null);
                if (!AgencyPasswordRules.Valid(firstUser.Password)) return (false, AgencyPasswordRules.Help, null);
                var normalized = NormalizePhone(firstUser.Phone);
                if ((await _context.AgencyUsers.AsNoTracking().Select(u => u.Phone).ToListAsync()).Any(p => NormalizePhone(p) == normalized))
                    return (false, "Bu telefon numarası zaten kayıtlı.", null);
                var user = new AgencyUser { Name = firstUser.Name.Trim(), Phone = firstUser.Phone.Trim(), IsActive = true };
                user.PasswordHash = Passwords.HashPassword(user, firstUser.Password);
                agency.Users.Add(user);
            }
            _context.Agencies.Add(agency);
            await _context.SaveChangesAsync();
            return (true, null, agency.Id);
        });

    public async Task<List<AgencySummaryDto>> GetSummariesAsync()
    {
        var agencies = await _context.Agencies.AsNoTracking()
            .OrderBy(a => a.Name).ThenBy(a => a.Id)
            .Select(a => new AgencySummaryDto
            {
                Id = a.Id,
                Name = a.Name,
                IsActive = a.IsActive,
                CanCreateConfirmedReservations = a.CanCreateConfirmedReservations,
                Notes = a.Notes,
                LastLoginAt = a.LastLoginAt,
                UserCount = a.Users.Count()
            })
            .ToListAsync();

        // Bakiye ekstreyle aynı kural (AgencyStatementRules): beklemede ve iptal kalan doğurmaz.
        var stats = await _context.Reservations.AsNoTracking()
            .Where(r => r.AgencyId != null)
            .GroupBy(r => r.AgencyId!.Value)
            .Select(g => new
            {
                AgencyId = g.Key,
                Count = g.Count(),
                Pending = g.Count(r => r.Status == ReservationStatus.Pending),
                Last = g.Max(r => r.CreatedAt),
                Balance = g.Sum(r => r.Status == ReservationStatus.Pending || r.Status == ReservationStatus.Cancelled
                    ? 0m : r.TotalPrice - r.PaidAmount)
            })
            .ToListAsync();
        var byAgency = stats.ToDictionary(s => s.AgencyId);
        foreach (var agency in agencies)
        {
            if (!byAgency.TryGetValue(agency.Id, out var s)) continue;
            agency.ReservationCount = s.Count;
            agency.PendingCount = s.Pending;
            agency.LastReservationAt = s.Last;
            agency.OpenBalance = s.Balance;
        }
        return agencies;
    }

    public Task<int> CountPendingRequestsAsync() =>
        _context.Reservations.AsNoTracking().CountAsync(r => r.AgencyId != null && r.Status == ReservationStatus.Pending);

    public async Task<List<AgencyRequestDto>> GetPendingRequestsAsync()
    {
        var rows = await _context.Reservations.AsNoTracking()
            .Where(r => r.AgencyId != null && r.Status == ReservationStatus.Pending)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Take(200)
            .Select(r => new AgencyRequestDto
            {
                Id = r.Id,
                AgencyId = r.AgencyId!.Value,
                AgencyName = r.Agency!.Name,
                RoomCode = r.Room.RoomCode,
                RoomName = r.Room.Name,
                GuestName = r.GuestName,
                GuestCount = r.GuestCount,
                ChildCount = r.ChildCount,
                ChildAges = r.ChildAges,
                BreakfastIncluded = r.BreakfastIncluded,
                CheckInDate = r.CheckInDate,
                CheckOutDate = r.CheckOutDate,
                TotalPrice = r.TotalPrice,
                AgencyNote = r.Notes,
                CreatedAt = r.CreatedAt,
                UpdatedAt = r.UpdatedAt
            })
            .ToListAsync();
        foreach (var row in rows)
            (row.AgentName, row.AgencyNote) = AgencyRequestNote.Parse(row.AgencyNote, row.AgencyName);
        return rows;
    }

    public Task<int> CountReservationsAsync(int agencyId) =>
        _context.Reservations.AsNoTracking().CountAsync(r => r.AgencyId == agencyId);

    public async Task<AgencyReservationGroupsDto> GetPanelReservationsAsync(int agencyId, DateTime today, int limit = 50)
    {
        var day = today.Date;
        var own = _context.Reservations.AsNoTracking().Where(r => r.AgencyId == agencyId);
        var active = own.Where(r => r.Status != ReservationStatus.Cancelled);
        var cancelled = own.Where(r => r.Status == ReservationStatus.Cancelled);
        return new AgencyReservationGroupsDto
        {
            Upcoming = await ListAsync(active.Where(r => r.CheckOutDate >= day).OrderBy(r => r.CheckInDate).ThenBy(r => r.Id), 500),
            Past = await ListAsync(active.Where(r => r.CheckOutDate < day).OrderByDescending(r => r.CheckInDate).ThenByDescending(r => r.Id), limit),
            PastTotal = await active.CountAsync(r => r.CheckOutDate < day),
            Cancelled = await ListAsync(cancelled.OrderByDescending(r => r.CheckInDate).ThenByDescending(r => r.Id), limit),
            CancelledTotal = await cancelled.CountAsync()
        };
    }

    private static Task<List<AgencyReservationListDto>> ListAsync(IQueryable<Reservation> query, int take) =>
        query.Take(take).Select(r => new AgencyReservationListDto
        {
            Id = r.Id,
            RoomId = r.RoomId,
            RoomName = r.Room.Name,
            RoomCode = r.Room.RoomCode,
            GuestName = r.GuestName,
            GuestCount = r.GuestCount,
            ChildCount = r.ChildCount,
            ChildAges = r.ChildAges,
            CheckInDate = r.CheckInDate,
            CheckOutDate = r.CheckOutDate,
            NightCount = (r.CheckOutDate - r.CheckInDate).Days,
            TotalPrice = r.TotalPrice,
            PaidAmount = r.PaidAmount,
            BreakfastIncluded = r.BreakfastIncluded,
            BoardType = r.BoardType, RatePlanName = r.RatePlanName,
            Status = r.Status.ToString(),
            CreatedAt = r.CreatedAt
        }).ToListAsync();

    public async Task<AgencyStatementDto?> GetStatementAsync(int agencyId, DateTime from, DateTime to)
    {
        var agency = await _context.Agencies.AsNoTracking().Where(a => a.Id == agencyId)
            .Select(a => new { a.Id, a.Name }).SingleOrDefaultAsync();
        if (agency == null) return null;
        var start = from.Date;
        var end = to.Date.AddDays(1);
        var rows = await _context.Reservations.AsNoTracking()
            .Where(r => r.AgencyId == agencyId && r.Status != ReservationStatus.Pending
                && r.CheckInDate >= start && r.CheckInDate < end)
            .OrderBy(r => r.CheckInDate).ThenBy(r => r.Id)
            .Select(r => new
            {
                r.Id, r.GuestName, r.Room.RoomCode, RoomName = r.Room.Name, r.CheckInDate, r.CheckOutDate,
                r.Status, r.TotalPrice, r.PaidAmount, r.BoardType, r.RatePlanName, r.BreakfastIncluded
            })
            .ToListAsync();
        var ids = rows.Select(r => r.Id).ToList();
        var entries = await _context.PaymentEntries.AsNoTracking()
            .Where(e => ids.Contains(e.ReservationId))
            .OrderBy(e => e.Date).ThenBy(e => e.Id)
            .Select(e => new { e.ReservationId, e.Date, e.Amount, e.Kind })
            .ToListAsync();
        var payments = entries.ToLookup(e => e.ReservationId);

        var statement = new AgencyStatementDto { AgencyId = agency.Id, AgencyName = agency.Name, From = start, To = to.Date };
        foreach (var r in rows)
        {
            var (amount, remaining) = AgencyStatementRules.Amounts(r.Status, r.TotalPrice, r.PaidAmount);
            statement.Rows.Add(new AgencyStatementRowDto
            {
                ReservationId = r.Id,
                GuestName = r.GuestName,
                RoomCode = r.RoomCode,
                RoomName = r.RoomName,
                CheckInDate = r.CheckInDate,
                CheckOutDate = r.CheckOutDate,
                Status = r.Status,
                BoardType = r.BoardType, RatePlanName = r.RatePlanName, BreakfastIncluded = r.BreakfastIncluded,
                Amount = amount,
                Paid = r.PaidAmount,
                Remaining = remaining,
                Payments = payments[r.Id].Select(e => new AgencyStatementPaymentDto { Date = e.Date, Amount = e.Amount, Kind = e.Kind }).ToList()
            });
        }
        return statement;
    }
}

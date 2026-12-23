using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// Heritage T3c: Dashboard ("Bugün") yalnızca GÜNLÜK. Bugünün girişleri/çıkışları, oda durumu, doluluk ve bugünün parası.
// Sorgular yalnızca bugüne dokunan kayıtları çeker; tüm geçmişi belleğe almaz (eski sürüm bütün rezervasyon ve
// giderleri okuyup yıllık grafik çiziyordu; o grafikler Raporlar sayfasında).
// SaaS farkları: hedefte Gelmedi (NoShow) yok; kara liste rozeti GuestBadges ile; kasa kutusu
// Heritage'daki gibi CashReportService ile (tahsilat defteri).
public class DashboardService : IDashboardService
{
    private const int PendingListSize = 8;
    private const int RecentListSize = 8;
    /// <summary>"Yaklaşan" kutusu: yarından itibaren en yakın girişler (oda başına satır, Giriş listesiyle aynı).</summary>
    public const int UpcomingListSize = 10;
    private const int PaymentAttentionSize = 8;
    /// <summary>Panoda uyarı veren ödeme durumları: tahsil edildi ama işlenmedi, iade sonucu bilinmiyor.</summary>
    public static readonly string[] PaymentAttentionStatuses = { "ReviewRequired", "RefundUnknown" };
    private const string GroupKeyPrefix = ReservationGroupKey.Prefix;
    /// <summary>"Geldi mi?" sorusunun geriye baktığı gün sayısı.</summary>
    public const int ArrivalCheckDays = 7;

    private readonly ApplicationDbContext _context;
    private readonly ILookupService _lookups;
    private readonly ITenantContext? _tenant;
    private LookupNames _sources = LookupNames.Defaults(LookupKind.ReservationSource);

    // Kaynak adları Tanım Listeleri'nden (Heritage; rezervasyon listesi ve önizlemeyle aynı).
    public DashboardService(ApplicationDbContext context, ILookupService? lookups = null, ITenantContext? tenant = null)
    {
        _context = context;
        _lookups = lookups ?? new LookupService(context);
        _tenant = tenant;
    }

    // Bu gece odayı gerçekten tutan durumlar (doluluk, gelir ve oda kartı bunlarla hesaplanır).
    private static bool Holds(ReservationStatus s) =>
        s == ReservationStatus.Confirmed || s == ReservationStatus.CheckedIn;

    // Onay/son rezervasyon işi: web sitesi grubu (ExternalId "GRP-…") tek iş, diğerleri kendi kaydı.
    private static bool IsGroup(string? key) => key?.StartsWith(GroupKeyPrefix, StringComparison.Ordinal) == true;
    private static string WorkKey(Reservation r) => IsGroup(r.ExternalId) ? r.ExternalId! : "#" + r.Id;

    public async Task<DashboardDto> GetDashboardDataAsync(DateTime? date = null)
    {
        _sources = await _lookups.GetNamesAsync(LookupKind.ReservationSource);
        var timeZoneId = _tenant?.IsResolved == true ? _tenant.Tenant.TimeZoneId : null;
        var today = (date ?? (_tenant?.IsResolved == true ? TenantTimeZone.NowIn(timeZoneId) : DateTime.Today)).Date;
        var tomorrow = today.AddDays(1);
        // CreatedAt UTC tutulur; "bugün alınan" otelin yerel takvim gününün UTC aralığıyla bulunur.
        var (createdFrom, createdTo) = _tenant?.IsResolved == true
            ? TenantTimeZone.DayBoundsUtc(today, timeZoneId)
            : (DateTime.SpecifyKind(today, DateTimeKind.Local).ToUniversalTime(),
                DateTime.SpecifyKind(tomorrow, DateTimeKind.Local).ToUniversalTime());

        var rooms = await _context.Rooms.AsNoTracking()
            .Where(r => r.IsActive)
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.RoomCode, r.Name })
            .ToListAsync();
        var activeRoomIds = rooms.Select(r => r.Id).ToHashSet();

        var reservations = await _context.Reservations.AsNoTracking()
            .Include(r => r.Room)
            .Where(r => r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                        && ((r.CheckInDate < tomorrow && r.CheckOutDate >= today)
                            || r.Status == ReservationStatus.CheckedIn
                            || r.Status == ReservationStatus.Pending
                            || (r.CreatedAt >= createdFrom && r.CreatedAt < createdTo)))
            .ToListAsync();

        var blockedRoomIds = (await _context.BlockedDates.AsNoTracking()
                .Where(b => b.StartDate < tomorrow && b.EndDate > today)
                .Select(b => new { b.RoomId, b.StartDate, b.EndDate })
                .ToListAsync())
            .Where(b => b.StartDate.Date <= today && b.EndDate.Date > today)
            .Select(b => b.RoomId)
            .ToHashSet();

        var todayExpenses = await _context.Expenses.AsNoTracking()
            .Where(e => e.Date >= today && e.Date < tomorrow)
            .SumAsync(e => (decimal?)e.Amount) ?? 0m;

        // Bugün kasaya giren: Kasa sayfasıyla aynı hesap (Heritage: Bugün kutusu CashReportService'i kullanır). Defter satırları,
        // iade ve geri alma eksi; "Önceki kayıt" ve onun geri alınması para hareketi değildir.
        var cash = await new CashReportService(_context).GetAsync(today, today, includeEntries: false);

        var day = new DashboardDay(reservations, today);
        var staying = day.Tonight;
        var arrivals = day.Arrivals;
        var departures = day.Departures;
        var inHouse = day.Tonight;
        var pending = reservations.Where(r => r.Status == ReservationStatus.Pending).ToList();
        var pendingGroups = pending.GroupBy(WorkKey).ToList();
        var createdToday = reservations
            .Where(r => r.CreatedAt >= createdFrom && r.CreatedAt < createdTo)
            .ToList();

        var occupiedRooms = staying.Where(r => activeRoomIds.Contains(r.RoomId))
            .Select(r => r.RoomId).Distinct().Count();

        // Bugün otelde olan misafirler: bu gece kalanlar + bugün çıkanlar + onaylı girişler.
        var onSiteToday = staying
            .Concat(departures)
            .Concat(day.Overdue)
            .Concat(arrivals.Where(r => Holds(r.Status)))
            .DistinctBy(r => r.Id);

        // En son alınan rezervasyonlar (iptal hariç). Grup tek satır; grubun tüm odaları ayrıca okunur ki sınırın
        // dışında kalan üyeler de oda sayısına girsin.
        var recentCandidates = await _context.Reservations.AsNoTracking()
            .Include(r => r.Room)
            .Where(r => r.Status != ReservationStatus.Cancelled)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Take(RecentListSize * 4)
            .ToListAsync();
        var recentKeys = recentCandidates.Select(WorkKey).Distinct().Take(RecentListSize).ToList();
        var recentGroupIds = recentKeys.Where(IsGroup).ToList();
        var recentGroupMembers = recentGroupIds.Count == 0 ? [] : await _context.Reservations.AsNoTracking()
            .Include(r => r.Room)
            .Where(r => r.Status != ReservationStatus.Cancelled && recentGroupIds.Contains(r.ExternalId!))
            .ToListAsync();
        var recentGroups = recentKeys
            .Select(key => IsGroup(key)
                ? recentGroupMembers.Where(r => r.ExternalId == key).OrderBy(r => r.Id).ToList()
                : recentCandidates.Where(r => WorkKey(r) == key).ToList())
            .Where(members => members.Count > 0)
            .ToList();

        // "Geldi mi?" — giriş günü geçmiş (son ArrivalCheckDays gün), giriş yapılmamış Onaylı kayıtlar. Bekleyenler kendi
        // kartında sorulur. Otomatik işaretleme yok; daha eskiler listeyi doldurmasın diye sorulmaz.
        var arrivalCheckFrom = today.AddDays(-ArrivalCheckDays);
        var arrivalCheck = await _context.Reservations.AsNoTracking()
            .Include(r => r.Room)
            .Where(r => r.Status == ReservationStatus.Confirmed && r.CheckInDate >= arrivalCheckFrom && r.CheckInDate < today)
            .OrderBy(r => r.CheckInDate).ThenBy(r => r.Room.RoomCode)
            .ToListAsync();

        // "Yaklaşan" (21.11.2026): girişi otelin yerel gününe göre yarın ya da sonra olan Onaylı/Bekleyen kayıtlar; en yakın
        // UpcomingListSize tanesi tek sınırlı sorguyla. Bugünkü girişler "Giriş" kutusunda. Grup (GRP-) odaları, Giriş listesi
        // gibi ayrı satırdır. Otel ayrımı DbContext sorgu süzgecinden.
        var upcoming = await _context.Reservations.AsNoTracking()
            .Include(r => r.Room)
            .Where(r => (r.Status == ReservationStatus.Confirmed || r.Status == ReservationStatus.Pending) && r.CheckInDate >= tomorrow)
            .OrderBy(r => r.CheckInDate).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Take(UpcomingListSize)
            .ToListAsync();

        // Onay bekleyen, son rezervasyon, bugünkü ve yaklaşan girişlerde "kart ödemesi alınamadı / bekleniyor" rozeti.
        var cardStates = await CardPaymentStateLoader.LoadAsync(_context,
            pending.Concat(recentGroups.SelectMany(g => g)).Concat(arrivals).Concat(upcoming).DistinctBy(r => r.Id));

        // Karar bekleyen kart ödemeleri: iptal edilmiş rezervasyona gelen tahsilat da sayılır (yalnız detayda görünüyordu).
        var attention = _context.Payments.AsNoTracking().Where(p => PaymentAttentionStatuses.Contains(p.Status));
        var paymentAttentionCount = await attention.CountAsync();
        var paymentAttention = paymentAttentionCount == 0 ? [] : await attention
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            .Take(PaymentAttentionSize)
            .Select(p => new DashboardPaymentAttentionDto
            {
                PaymentId = p.Id, ReservationId = p.ReservationId, GuestName = p.Reservation.GuestName,
                Amount = p.Amount, Currency = p.Currency, Status = p.Status, CreatedAt = p.CreatedAt
            })
            .ToListAsync();

        var dto = new DashboardDto
        {
            Date = today,
            TotalRooms = rooms.Count,
            OccupiedRooms = occupiedRooms,
            OccupancyRate = rooms.Count > 0 ? Math.Round((double)occupiedRooms / rooms.Count * 100, 1) : 0,
            InHouseGuests = staying.Sum(r => r.GuestCount + r.ChildCount),
            PendingReservations = pendingGroups.Count,

            Arrivals = arrivals.Select(r =>
            {
                var item = MapStay(r);
                item.CardPaymentState = cardStates.GetValueOrDefault(r.Id);
                return item;
            }).ToList(),
            Departures = departures.Select(MapStay).ToList(),
            InHouse = inHouse.Select(MapStay).ToList(),
            OverdueDepartures = day.Overdue.Select(MapStay).ToList(),
            PendingList = pendingGroups
                .OrderBy(g => g.Min(r => r.CheckInDate))
                .ThenBy(g => g.Min(r => r.Id))
                .Take(PendingListSize)
                .Select(g => MapGroup(g.OrderBy(r => r.Id).ToList(), cardStates))
                .ToList(),
            RecentList = recentGroups.Select(g => MapGroup(g, cardStates)).ToList(),
            ArrivalCheckList = arrivalCheck.Select(MapStay).ToList(),
            Upcoming = upcoming.Select(r =>
            {
                var item = MapStay(r);
                item.CardPaymentState = cardStates.GetValueOrDefault(r.Id);
                return item;
            }).ToList(),

            TonightRevenue = staying.Sum(r => r.NightCount > 0 ? Math.Round(r.TotalPrice / r.NightCount, 2) : 0m),
            OpenBalance = onSiteToday.Sum(r => Math.Max(r.TotalPrice - r.PaidAmount, 0m)),
            NewReservationCount = createdToday.Count,
            NewReservationAmount = createdToday.Sum(r => r.TotalPrice),
            TodayExpenses = todayExpenses,
            CashNet = cash.Net,
            CashMethods = cash.Methods.Where(c => c.Net != 0)
                .Select(c => new DashboardCashMethodDto { Name = c.Name, Net = c.Net })
                .ToList(),
            PaymentAttentionCount = paymentAttentionCount,
            PaymentAttention = paymentAttention
        };

        // Heritage Faz 6.8b: kara listedeki misafirin satırı işaretlenir (grup satırı ilk odanın misafiriyle).
        var listed = dto.Arrivals.Concat(dto.Departures).Concat(dto.InHouse).Concat(dto.PendingList).Concat(dto.RecentList).Concat(dto.ArrivalCheckList).Concat(dto.OverdueDepartures).Concat(dto.Upcoming).ToList();
        var badges = await GuestBadges.LoadAsync(_context, listed.Select(i => i.Id));
        foreach (var item in listed)
            item.IsBlacklistedGuest = badges.GetValueOrDefault(item.Id).IsBlacklisted;

        foreach (var room in rooms)
        {
            var stay = staying.FirstOrDefault(r => r.RoomId == room.Id);
            var leaving = departures.FirstOrDefault(r => r.RoomId == room.Id);
            var arrivingToday = stay != null && stay.CheckInDate.Date == today;

            var state = (stay, leaving) switch
            {
                (not null, not null) when arrivingToday => DashboardRoomState.Turnover,
                (not null, _) => arrivingToday ? DashboardRoomState.Arrival : DashboardRoomState.Occupied,
                (null, not null) => DashboardRoomState.Departure,
                _ => blockedRoomIds.Contains(room.Id) ? DashboardRoomState.Blocked : DashboardRoomState.Free
            };

            var shown = stay ?? leaving;
            dto.Rooms.Add(new DashboardRoomStatusDto
            {
                RoomId = room.Id,
                RoomCode = room.RoomCode,
                RoomName = room.Name,
                State = state,
                OverdueReservationId = day.Overdue.FirstOrDefault(r => r.RoomId == room.Id)?.Id,
                GuestName = shown?.GuestName,
                ReservationId = shown?.Id
            });
        }

        return dto;
    }

    // Grup (GRP-) tek satır: ilk odanın kaydı + tüm odaların kodu, kişi sayısı ve tutarı.
    private DashboardStayDto MapGroup(List<Reservation> members, Dictionary<int, GuestCardPaymentState> cardStates)
    {
        var item = MapStay(members[0]);
        item.RoomCount = members.Count;
        item.RoomCode = string.Join(", ", members.Select(r => r.Room.RoomCode));
        item.RoomName = string.Join(", ", members.Select(r => r.Room.Name));
        item.MixedDates = members.Any(r => r.CheckInDate != item.CheckInDate || r.CheckOutDate != item.CheckOutDate);
        item.GuestCount = members.Sum(r => r.GuestCount);
        item.ChildCount = members.Sum(r => r.ChildCount);
        item.TotalPrice = members.Sum(r => r.TotalPrice);
        item.Balance = members.Where(r => ReservationStatusRules.HoldsRoom(r.Status))
            .Sum(r => Math.Max(r.TotalPrice - r.PaidAmount, 0m));
        item.CreatedAt = members.Max(r => r.CreatedAt);
        item.CardPaymentState = cardStates.GetValueOrDefault(members[0].Id);
        item.DepositShortfall = members.Sum(r => r.PaidAmount) > 0
            ? PrepaymentDeposit.Shortfall(members
                .Select(r => new PrepaymentDeposit.Row(r.Status == ReservationStatus.Pending, r.PaidAmount, r.TotalPrice, r.PrepaymentAmount))
                .ToList())
            : 0;
        return item;
    }

    private DashboardStayDto MapStay(Reservation r) => new()
    {
        CreatedAt = r.CreatedAt,
        Id = r.Id,
        GuestName = r.GuestName,
        GuestPhone = r.GuestPhone,
        RoomName = r.Room?.Name ?? string.Empty,
        RoomCode = r.Room?.RoomCode ?? string.Empty,
        CheckInDate = r.CheckInDate,
        CheckOutDate = r.CheckOutDate,
        Nights = r.NightCount,
        GuestCount = r.GuestCount,
        ChildCount = r.ChildCount,
        TotalPrice = r.TotalPrice,
        Balance = ReservationStatusRules.HoldsRoom(r.Status) ? Math.Max(r.TotalPrice - r.PaidAmount, 0m) : 0m,
        Status = GetStatusText(r.Status),
        StatusCode = r.Status,
        StatusClass = r.Status switch
        {
            ReservationStatus.Pending => "pending",
            ReservationStatus.Confirmed => "confirmed",
            ReservationStatus.CheckedIn => "checkedin",
            ReservationStatus.CheckedOut => "checkedout",
            ReservationStatus.NoShow => "noshow",
            _ => "cancelled"
        },
        Source = GetSourceText(r.Source)
    };

    private string GetSourceText(string source) => _sources[source];

    private static string GetStatusText(ReservationStatus status) => status switch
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

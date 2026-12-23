using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Repositories;

public class ReservationRepository : IReservationRepository
{
    private readonly ApplicationDbContext _context;

    public ReservationRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<bool> HasConflictAsync(int roomId, DateTime checkIn, DateTime checkOut, int? excludeReservationId = null)
    {
        // Aynı oda + tarih aralığı çakışma kontrolü
        // İptal edilmiş rezervasyonları hariç tut
        var query = _context.Reservations
            .Where(r => r.RoomId == roomId
                     && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                     && r.CheckInDate < checkOut
                     && r.CheckOutDate > checkIn);

        if (excludeReservationId.HasValue)
        {
            query = query.Where(r => r.Id != excludeReservationId.Value);
        }

        return await query.AnyAsync();
    }

    public async Task<Reservation> CreateAsync(Reservation reservation)
    {
        await _context.Reservations.AddAsync(reservation);
        await _context.SaveChangesAsync();
        return reservation;
    }

    public async Task<Reservation?> GetByIdAsync(int id)
    {
        return await _context.Reservations.FindAsync(id);
    }

    public async Task<Reservation?> GetByIdWithRoomAsync(int id)
    {
        return await _context.Reservations
            .Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == id);
    }

    public async Task<(List<Reservation> Items, int TotalCount)> GetFilteredAsync(ReservationFilterDto filter)
    {
        var query = BuildFilteredQuery(filter);

        var totalCount = await query.CountAsync();

        query = filter.SortBy switch
        {
            "CheckInDate" => filter.SortDir == "asc" ? query.OrderBy(r => r.CheckInDate) : query.OrderByDescending(r => r.CheckInDate),
            "CheckOutDate" => filter.SortDir == "asc" ? query.OrderBy(r => r.CheckOutDate) : query.OrderByDescending(r => r.CheckOutDate),
            "CreatedAt" => filter.SortDir == "asc" ? query.OrderBy(r => r.CreatedAt) : query.OrderByDescending(r => r.CreatedAt),
            "TotalPrice" => filter.SortDir == "asc" ? query.OrderBy(r => r.TotalPrice) : query.OrderByDescending(r => r.TotalPrice),
            "GuestName" => filter.SortDir == "asc" ? query.OrderBy(r => r.GuestName) : query.OrderByDescending(r => r.GuestName),
            _ => query.OrderByDescending(r => r.CheckInDate)
        };

        var items = await query
            .Skip((filter.Page - 1) * filter.PageSize)
            .Take(filter.PageSize)
            .ToListAsync();

        return (items, totalCount);
    }

    // "Ödemesi Eksik" filtresinde listenin üstündeki toplam ücret / kalan ödeme (bütün sayfalar).
    public async Task<(decimal TotalPrice, decimal RemainingPayment)> GetFilteredPaymentTotalsAsync(ReservationFilterDto filter)
    {
        var totals = await BuildFilteredQuery(filter)
            .GroupBy(_ => 1)
            .Select(group => new
            {
                TotalPrice = group.Sum(r => r.TotalPrice),
                RemainingPayment = group.Sum(r => r.TotalPrice - r.PaidAmount)
            })
            .SingleOrDefaultAsync();

        return totals == null ? (0m, 0m) : (totals.TotalPrice, totals.RemainingPayment);
    }

    private IQueryable<Reservation> BuildFilteredQuery(ReservationFilterDto filter)
    {
        var query = _context.Reservations
            .Include(r => r.Room)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(filter.SearchTerm))
        {
            var term = filter.SearchTerm.ToLower();
            // 06.07.2026: Notes'ta da arama yapılıyor artık — acente rezervasyonlarının
            // Notes alanına rezervasyonu yapan kişinin adı/telefonu yazılıyor, bu sayede
            // "hangi acente temsilcisi rezervasyon yapmış" diye de arama yapılabiliyor.
            query = query.Where(r =>
                r.GuestName.ToLower().Contains(term) ||
                (r.GuestPhone != null && r.GuestPhone.Contains(term)) ||
                (r.GuestEmail != null && r.GuestEmail.ToLower().Contains(term)) ||
                (r.Notes != null && r.Notes.ToLower().Contains(term)) ||
                // Grup kimliği (GRP-…) ile aranınca grubun bütün odaları listelenir (listedeki grup bağlantısı).
                (r.ExternalId != null && r.ExternalId.ToLower().Contains(term)));
        }

        if (filter.RoomId.HasValue)
            query = query.Where(r => r.RoomId == filter.RoomId.Value);

        if (filter.Status.HasValue)
            query = query.Where(r => r.Status == filter.Status.Value);

        if (!string.IsNullOrEmpty(filter.Source))
            query = query.Where(r => r.Source == filter.Source);

        if (filter.AgencyOnly == true)
            query = query.Where(r => r.AgencyId != null);

        if (filter.ExcludeCancelled == true)
            query = query.Where(r => r.Status != ReservationStatus.Cancelled);

        // Ödeme Durumu filtresi (06.07.2026 eklendi)
        if (filter.PaymentStatus.HasValue)
        {
            query = filter.PaymentStatus.Value switch
            {
                PaymentFilterOption.Incomplete => query.Where(r => r.PaidAmount < r.TotalPrice),
                PaymentFilterOption.Unpaid => query.Where(r => r.PaidAmount <= 0),
                PaymentFilterOption.Partial => query.Where(r => r.PaidAmount > 0 && r.PaidAmount < r.TotalPrice),
                PaymentFilterOption.FullyPaid => query.Where(r => r.PaidAmount >= r.TotalPrice),
                _ => query
            };
        }

        if (filter.DateFrom.HasValue)
            query = query.Where(r => r.CheckInDate >= filter.DateFrom.Value);

        if (filter.DateTo.HasValue)
            query = query.Where(r => r.CheckInDate <= filter.DateTo.Value);

        if (filter.OverdueCheckout == true)
        {
            var today = DateTime.Today;
            query = query.Where(r => r.Status == ReservationStatus.CheckedIn && r.CheckOutDate < today);
        }

        // "Bugün Çıkış": çıkış tarihi bugün; saat bileşenine karşı [bugün, yarın) aralığı. SaaS farkı: Heritage'daki
        // gibi yalnız gelmeyeni değil (hedefte NoShow yok) iptal edileni de dışarıda bırakır.
        if (filter.CheckoutToday == true)
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            query = query.Where(r => r.CheckOutDate >= today && r.CheckOutDate < tomorrow && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow);
        }

        // "Konaklayanlar": CheckInDate <= bugün < CheckOutDate (çıkış günü sayılmaz), iptal edilen hariç.
        if (filter.CurrentlyStaying == true)
        {
            var today = DateTime.Today;
            query = query.Where(r => r.CheckInDate <= today && r.CheckOutDate > today && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow);
        }

        return query;
    }

    public async Task UpdateAsync(Reservation reservation)
    {
        // A tracked row writes only the columns that changed. Update() marks every column modified and would write a
        // stale snapshot back over a concurrent change (e.g. return a moved reservation to its old room).
        if (_context.Entry(reservation).State == EntityState.Detached)
            _context.Reservations.Update(reservation);
        await _context.SaveChangesAsync();
    }

    public async Task DeleteAsync(Reservation reservation)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync();

        var payments = await _context.Payments
            .Where(p => p.ReservationId == reservation.Id)
            .ToListAsync();

        if (payments.Count > 0)
            _context.Payments.RemoveRange(payments);

        // Preserve the durable channel inbox when its linked PMS reservation is removed.
        foreach (var revision in await _context.ChannelBookingRevisions.Where(r => r.ReservationId == reservation.Id).ToListAsync())
            revision.ReservationId = null;
        _context.ReservationChanges.RemoveRange(await _context.ReservationChanges
            .Where(c => c.ReservationId == reservation.Id).ToListAsync());
        _context.Reservations.Remove(reservation);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task SaveChangesAsync()
    {
        await _context.SaveChangesAsync();
    }
}

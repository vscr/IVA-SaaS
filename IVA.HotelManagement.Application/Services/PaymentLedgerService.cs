using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IVA.HotelManagement.Application.Services;

/// <summary>Heritage: panelden tahsilat al / geri al. Bkz. <see cref="IPaymentLedgerService"/>.</summary>
public class PaymentLedgerService : IPaymentLedgerService
{
    // Kuruş farkı: formdaki tutar kalanla aynı yazıldığında yuvarlama yüzünden reddedilmesin.
    private const decimal Tolerance = 0.004m;

    private const string ChangedMeanwhile =
        "Rezervasyonun ödemesi bu sırada başka bir işlemle değişti. Sayfayı yenileyip tekrar deneyin.";

    private readonly ApplicationDbContext _context;
    private readonly ILogger<PaymentLedgerService> _logger;
    private readonly ILookupService _lookups;

    public PaymentLedgerService(ApplicationDbContext context, ILogger<PaymentLedgerService>? logger = null, ILookupService? lookups = null)
    {
        _context = context;
        _lookups = lookups ?? new LookupService(context);
        _logger = logger ?? NullLogger<PaymentLedgerService>.Instance;
    }

    public async Task<PaymentLedgerDto?> GetAsync(int reservationId)
    {
        var reservation = await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.Id, r.GuestName, r.TotalPrice, r.PaidAmount, r.Status, r.PaymentMethod })
            .FirstOrDefaultAsync();
        if (reservation == null) return null;

        var entries = await _context.PaymentEntries.AsNoTracking()
            .Where(e => e.ReservationId == reservationId)
            .OrderByDescending(e => e.Date).ThenByDescending(e => e.Id)
            .ToListAsync();
        var reversed = entries.Where(e => e.ReversesEntryId != null).Select(e => e.ReversesEntryId!.Value).ToHashSet();

        var names = await _lookups.GetNamesAsync(LookupKind.PaymentMethod);
        var methods = (await _lookups.GetAsync(LookupKind.PaymentMethod, activeOnly: true))
            .Select(i => new PaymentMethodOption(i.Code, i.NameTr)).ToList();

        var dto = new PaymentLedgerDto
        {
            ReservationId = reservation.Id,
            GuestName = reservation.GuestName,
            TotalPrice = reservation.TotalPrice,
            PaidAmount = reservation.PaidAmount,
            Methods = methods,
            DefaultMethod = methods.Any(m => m.Code == reservation.PaymentMethod)
                ? reservation.PaymentMethod
                : methods.FirstOrDefault()?.Code ?? string.Empty,
            Entries = entries.Select(e => new PaymentEntryDto
            {
                Id = e.Id,
                Date = e.Date,
                CreatedAt = e.CreatedAt,
                Amount = e.Amount,
                Kind = e.Kind,
                Method = e.Method,
                MethodName = names[e.Method],
                Note = e.Note,
                CreatedBy = e.CreatedBy,
                IsOnline = e.PaymentId != null,
                IsReversed = reversed.Contains(e.Id),
                CanReverse = IsReversible(e) && !reversed.Contains(e.Id)
            }).ToList()
        };
        // Gelmedi (no-show) dahil: sonradan tahsilat (ör. no-show ücreti) girilebilir; yalnız iptalde kapalı.
        dto.CanCollect = reservation.Status != ReservationStatus.Cancelled && dto.Remaining > 0 && methods.Count > 0;
        return dto;
    }

    public Task<(bool Success, string? Error)> CollectAsync(int reservationId, decimal amount, string? method,
        DateTime? date, string? note, string? actor) => CollectCoreAsync(reservationId, amount, method, date, note, actor, null);

    public Task<(bool Success, string? Error)> CollectAsync(int reservationId, decimal amount, string? method,
        DateTime? date, string? note, string? actor, long expectedVersion) =>
        CollectCoreAsync(reservationId, amount, method, date, note, actor, expectedVersion);

    private async Task<(bool Success, string? Error)> CollectCoreAsync(int reservationId, decimal amount, string? method,
        DateTime? date, string? note, string? actor, long? expectedVersion)
    {
        amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
            return (false, "Tutar sıfırdan büyük olmalı.");

        var day = (date ?? DateTime.Today).Date;
        if (day > DateTime.Today)
            return (false, "İleri bir tarih seçilemez.");

        var reservation = await _context.Reservations.FirstOrDefaultAsync(r => r.Id == reservationId);
        if (reservation == null)
            return (false, "Rezervasyon bulunamadı.");
        await _context.Entry(reservation).ReloadAsync();
        // Same form, including a sequential retry of a partial payment, must not create another entry.
        // SaveChanges also checks the existing concurrency token for simultaneous requests.
        if (expectedVersion is { } version
            && Math.Abs(ReservationService.VersionOf(reservation) - version) >= TimeSpan.TicksPerMicrosecond)
            return (false, ChangedMeanwhile);

        // Rezervasyonun kendi yöntemi pasif olsa da seçilebilir (formda önceden seçili gelir); başkası aktif olmalı (Heritage).
        if (string.IsNullOrWhiteSpace(method)
            || (method != reservation.PaymentMethod && !await _lookups.ExistsAsync(LookupKind.PaymentMethod, method))
            || (method == reservation.PaymentMethod && !await _lookups.ExistsAsync(LookupKind.PaymentMethod, method, activeOnly: false)))
            return (false, "Geçerli bir ödeme yöntemi seçin.");

        if (reservation.Status == ReservationStatus.Cancelled)
            return (false, "İptal edilmiş rezervasyona tahsilat girilemez.");

        var remaining = reservation.TotalPrice - reservation.PaidAmount;
        if (remaining <= 0)
            return (false, "Bu rezervasyonun kalan ödemesi yok.");
        if (amount > remaining + Tolerance)
            return (false, $"Tutar kalan bakiyeyi (₺{MoneyFormat.N2(remaining)}) aşamaz. Fazlası için önce toplam tutarı artırın.");

        PaymentLedger.Record(_context, reservation, Math.Min(amount, remaining), PaymentEntryKind.Collection,
            method, actor, note: note, date: day);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();
            return (false, ChangedMeanwhile);
        }

        _logger.LogInformation("Tahsilat alındı. ReservationId={ReservationId}, Amount={Amount}, Method={Method}, By={By}",
            reservationId, amount, method, actor);
        return (true, null);
    }

    public async Task<(bool Success, string? Error, int ReservationId)> ReverseAsync(int entryId, string? actor)
    {
        var entry = await _context.PaymentEntries.FirstOrDefaultAsync(e => e.Id == entryId);
        if (entry == null)
            return (false, "Tahsilat kaydı bulunamadı.", 0);
        if (!IsReversible(entry))
            return (false, entry.PaymentId != null
                ? "Online ödeme geri alınamaz; iade, Ödeme İşlem Geçmişi'ndeki \"İade et\" ile yapılır."
                : "Bu satır geri alınamaz.", entry.ReservationId);
        if (await _context.PaymentEntries.AnyAsync(e => e.ReversesEntryId == entryId))
            return (false, "Bu tahsilat zaten geri alınmış.", entry.ReservationId);

        var reservation = await _context.Reservations.FirstAsync(r => r.Id == entry.ReservationId);
        await _context.Entry(reservation).ReloadAsync();
        if (reservation.PaidAmount < entry.Amount - Tolerance)
            return (false, $"Geri alınamıyor: rezervasyonda alınmış görünen tutar (₺{MoneyFormat.N2(reservation.PaidAmount)}) bu satırdan az; bir kısmı iade edilmiş olabilir.", entry.ReservationId);

        PaymentLedger.Record(_context, reservation, -entry.Amount, PaymentEntryKind.Reversal, entry.Method, actor,
            note: $"{entry.Date:dd.MM.yyyy} tarihli ₺{MoneyFormat.N2(entry.Amount)} geri alındı", reversesEntryId: entry.Id);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();
            return (false, ChangedMeanwhile, entry.ReservationId);
        }
        catch (DbUpdateException)
        {
            // Aynı satırın eşzamanlı ikinci geri alması benzersiz indekse takılır.
            _context.ChangeTracker.Clear();
            return (false, "Bu tahsilat zaten geri alınmış.", entry.ReservationId);
        }

        _logger.LogInformation("Tahsilat geri alındı. EntryId={EntryId}, ReservationId={ReservationId}, Amount={Amount}, By={By}",
            entryId, entry.ReservationId, entry.Amount, actor);
        return (true, null, entry.ReservationId);
    }

    private static bool IsReversible(PaymentEntry e) =>
        e.PaymentId == null && e.Amount > 0 && e.Kind is PaymentEntryKind.Collection or PaymentEntryKind.Opening;
}

using System.Globalization;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using F = IVA.HotelManagement.Core.Helpers.ReservationChangeFields;

namespace IVA.HotelManagement.Application.Services;

/// <summary>Rezervasyon değişikliklerini ve tahsilatları okunur geçmiş satırlarına çevirir.</summary>
public class ReservationHistoryService : IReservationHistoryService
{
    private static readonly CultureInfo Tr = new("tr-TR");

    private readonly ApplicationDbContext _context;
    private readonly ILookupService _lookups;
    private readonly ITenantContext? _tenant;

    public ReservationHistoryService(ApplicationDbContext context, ILookupService lookups, ITenantContext? tenant = null)
    {
        _context = context;
        _lookups = lookups;
        _tenant = tenant;
    }

    public async Task<List<ReservationHistoryItemDto>> GetAsync(int reservationId)
    {
        var reservation = await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.CreatedAt, r.Source, r.Currency })
            .FirstOrDefaultAsync();
        if (reservation == null) return [];

        var changes = await _context.ReservationChanges.AsNoTracking()
            .Where(c => c.ReservationId == reservationId)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .ToListAsync();
        var entries = await _context.PaymentEntries.AsNoTracking()
            .Where(e => e.ReservationId == reservationId)
            .Select(e => new { e.Id, e.CreatedAt, e.Amount, e.Kind, e.Method, e.CreatedBy, Online = e.PaymentId != null })
            .ToListAsync();

        var sources = await _lookups.GetNamesAsync(LookupKind.ReservationSource);
        var methods = await _lookups.GetNamesAsync(LookupKind.PaymentMethod);
        var roomIds = changes.Where(c => c.Field == F.Room).SelectMany(c => new[] { c.OldValue, c.NewValue })
            .Select(v => int.TryParse(v, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
        var rooms = roomIds.Count == 0 ? new Dictionary<int, string>() : await _context.Rooms.AsNoTracking()
            .Where(r => roomIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.RoomCode);
        var agencyIds = changes.Where(c => c.Field == F.Agency).SelectMany(c => new[] { c.OldValue, c.NewValue })
            .Select(v => int.TryParse(v, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
        var agencies = agencyIds.Count == 0 ? new Dictionary<int, string>() : await _context.Agencies.AsNoTracking()
            .Where(a => agencyIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name);

        string Money(string? raw) => decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var m)
            ? MoneyText(m, reservation.Currency) : Empty(raw);
        string Room(string? raw) => int.TryParse(raw, out var id) ? rooms.GetValueOrDefault(id, "#" + id) : Empty(raw);
        string Agency(string? raw) => int.TryParse(raw, out var id) ? agencies.GetValueOrDefault(id, "#" + id) : "yok";

        string? Line(ReservationChange c) => c.Field switch
        {
            F.Created => $"Rezervasyonu oluşturdu (kaynak: {sources[c.NewValue ?? reservation.Source]})",
            F.CheckIn => Arrow("Giriş tarihi", Date(c.OldValue), Date(c.NewValue)),
            F.CheckOut => Arrow("Çıkış tarihi", Date(c.OldValue), Date(c.NewValue)),
            F.Room => Arrow("Oda", Room(c.OldValue), Room(c.NewValue)),
            F.Adults => Arrow("Yetişkin", Empty(c.OldValue), Empty(c.NewValue)),
            F.Children => Arrow("Çocuk", Empty(c.OldValue), Empty(c.NewValue)),
            F.ChildAges => Arrow("Çocuk yaşları", Empty(c.OldValue), Empty(c.NewValue)),
            F.TotalPrice => Arrow("Toplam tutar", Money(c.OldValue), Money(c.NewValue)),
            F.Currency => Arrow("Para birimi", Empty(c.OldValue), Empty(c.NewValue)),
            F.Status => Arrow("Durum", Status(c.OldValue), Status(c.NewValue)),
            F.GuestName => Personal("Misafir adı", c),
            F.Phone => Personal("Telefon", c),
            F.Email => Personal("E-posta", c),
            F.Notes => Personal("Not", c),
            F.Passport => c.OldValue == null ? "Pasaport numarasını ekledi"
                : c.NewValue == null ? "Pasaport numarasını sildi" : "Pasaport numarasını değiştirdi",
            F.Source => Arrow("Kaynak", c.OldValue == null ? "boş" : sources[c.OldValue], c.NewValue == null ? "boş" : sources[c.NewValue]),
            F.PaymentMethod => Arrow("Ödeme yöntemi", c.OldValue == null ? "boş" : methods[c.OldValue], c.NewValue == null ? "boş" : methods[c.NewValue]),
            F.Agency => Arrow("Acente", Agency(c.OldValue), Agency(c.NewValue)),
            F.Invoice => c.NewValue == "true" ? "Fatura kesildi olarak işaretledi" : "Fatura işaretini kaldırdı",
            F.ExtraAdded => $"Ek hizmet ekledi: {Empty(c.NewValue)}",
            F.ExtraRemoved => $"Ek hizmeti çıkardı: {Empty(c.OldValue)}",
            _ => null
        };

        var items = changes
            .GroupBy(c => (c.CreatedAt, c.Actor))
            .Select(g => new ReservationHistoryItemDto
            {
                At = Local(g.Key.CreatedAt),
                Actor = g.Key.Actor,
                Kind = g.Any(c => c.Field == F.Created) ? "created" : "change",
                Lines = g.Select(Line).OfType<string>().ToList()
            })
            .Where(i => i.Lines.Count > 0)
            .ToList();

        // Geçmiş kaydı başlamadan önce açılmış rezervasyon: oluşturma anı kayıttan bilinir, kim bilinmez.
        if (!changes.Any(c => c.Field == F.Created))
            items.Add(new ReservationHistoryItemDto
            {
                At = Local(reservation.CreatedAt),
                Kind = "created",
                Lines = [$"Rezervasyon oluşturuldu (kaynak: {sources[reservation.Source]})"]
            });

        items.AddRange(entries.Select(e => new ReservationHistoryItemDto
        {
            At = Local(e.CreatedAt),
            Actor = e.CreatedBy,
            Kind = "payment",
            Lines = [$"{new PaymentEntryDto { Kind = e.Kind }.KindName} {SignedMoney(e.Amount)} · {methods[e.Method]}{(e.Online ? " (online)" : "")}"
                     + (e.Kind == PaymentEntryKind.Opening ? " — tahsilat defterinden önce alınmış tutar" : "")]
        }));

        // Aynı anda tahsilat ve değişiklik (ör. ödeme onayı): değişiklik önce okunur.
        return items
            .OrderByDescending(i => i.At)
            .ThenBy(i => i.Kind == "payment" ? 0 : 1)
            .ToList();
    }

    private DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(
        DateTime.SpecifyKind(utc, DateTimeKind.Utc),
        TenantTimeZone.Resolve(_tenant?.IsResolved == true ? _tenant.Tenant.TimeZoneId : null));

    private static string Arrow(string label, string before, string after) => $"{label}: {before} → {after}";

    private static string Personal(string label, ReservationChange c) =>
        c.OldValue == null ? $"{label} eklendi"
        : c.NewValue == null ? $"{label} silindi" : $"{label} değiştirildi";

    private static string Empty(string? raw) => string.IsNullOrWhiteSpace(raw) ? "boş" : raw;

    private static string Date(string? raw) =>
        DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("d MMM yyyy", Tr) : Empty(raw);

    private static string Status(string? raw) => Enum.TryParse<ReservationStatus>(raw, out var s)
        ? s switch
        {
            ReservationStatus.Pending => "Bekliyor",
            ReservationStatus.Confirmed => "Onaylı",
            ReservationStatus.CheckedIn => "Konaklıyor",
            ReservationStatus.CheckedOut => "Çıkış Yaptı",
            ReservationStatus.Cancelled => "İptal",
            ReservationStatus.NoShow => "Gelmedi",
            _ => raw!
        }
        : Empty(raw);

    private static string MoneyText(decimal amount, string? currency) =>
        currency is null or "TL" or "TRY" ? "₺" + amount.ToString("N2", Tr) : $"{amount.ToString("N2", Tr)} {currency}";

    private static string SignedMoney(decimal amount) => (amount < 0 ? "−₺" : "₺") + Math.Abs(amount).ToString("N2", Tr);

}

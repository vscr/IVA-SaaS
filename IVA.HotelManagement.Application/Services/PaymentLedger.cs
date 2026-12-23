using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage: <see cref="Reservation.PaidAmount"/>'ı değiştiren tek yer. Her değişiklik bir <see cref="PaymentEntry"/>
/// satırıyla birlikte yazılır; toplam her zaman satırların toplamına eşittir. Kaydetmez: çağıran kendi işleminde
/// SaveChanges yapar (PaidAmount eşzamanlılık belirteci olduğundan araya giren başka yazım kaydı reddettirir).
/// </summary>
public static class PaymentLedger
{
    /// <summary>Online ödemenin satırlarında "kim" alanı.</summary>
    public const string OnlineActor = "Online ödeme";

    /// <summary>Kullanıcı olmadan çalışan işler.</summary>
    public const string SystemActor = "Sistem";

    /// <summary>Tutarı ekler (eksi tutar düşer) ve satırı yazar. Sıfır tutarda bir şey yapmaz.</summary>
    public static PaymentEntry? Record(ApplicationDbContext db, Reservation reservation, decimal amount,
        PaymentEntryKind kind, string method, string? actor, int? paymentId = null, string? note = null,
        DateTime? date = null, int? reversesEntryId = null)
    {
        if (amount == 0) return null;
        reservation.PaidAmount += amount;
        return AddEntry(db, reservation, amount, kind, method, actor, paymentId, note, date, reversesEntryId);
    }

    /// <summary>
    /// Mevcut tutar hesabını (gruba paylaştırma, kuruş sabitleme) bozmadan defter tutmak için: <paramref name="before"/>
    /// ile güncel <see cref="Reservation.PaidAmount"/> arasındaki farkı satır olarak yazar.
    /// </summary>
    public static PaymentEntry? Track(ApplicationDbContext db, Reservation reservation, decimal before,
        PaymentEntryKind kind, string method, string? actor, int? paymentId = null, string? note = null)
    {
        var delta = reservation.PaidAmount - before;
        return delta == 0 ? null : AddEntry(db, reservation, delta, kind, method, actor, paymentId, note, null, null);
    }

    private static PaymentEntry AddEntry(ApplicationDbContext db, Reservation reservation, decimal amount,
        PaymentEntryKind kind, string method, string? actor, int? paymentId, string? note, DateTime? date, int? reversesEntryId)
    {
        var entry = new PaymentEntry
        {
            ReservationId = reservation.Id,
            Reservation = reservation,
            Date = (date ?? DateTime.Today).Date,
            Amount = amount,
            Kind = kind,
            Method = method,
            CreatedBy = Truncate(actor, 100),
            PaymentId = paymentId,
            Note = Truncate(note?.Trim(), PaymentEntry.NoteMaxLength),
            ReversesEntryId = reversesEntryId
        };
        db.PaymentEntries.Add(entry);
        return entry;
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];
}

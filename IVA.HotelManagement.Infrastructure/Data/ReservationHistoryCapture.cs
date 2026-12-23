using System.Globalization;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.EntityFrameworkCore;
using F = IVA.HotelManagement.Core.Helpers.ReservationChangeFields;

namespace IVA.HotelManagement.Infrastructure.Data;

/// <summary>
/// 05.10.2026 (Faz 6.3): SaveChanges öncesi rezervasyondaki değişiklikleri <see cref="ReservationChange"/> satırı olarak
/// aynı kayda ekler — panel, misafir, acente, iCal, Channex, ödeme, süre aşımı hiçbir yol atlanmaz. Yalnız izlenen alanlar
/// yazılır; değeri değişmeyen (aynısı yeniden atanan) alan satır üretmez. ExecuteUpdate ile yapılan değişiklik yakalanmaz:
/// izlenen bir alanı öyle yazma.
/// </summary>
public static class ReservationHistoryCapture
{
    private static readonly (string Property, string Field)[] Tracked =
    [
        (nameof(Reservation.CheckInDate), F.CheckIn),
        (nameof(Reservation.CheckOutDate), F.CheckOut),
        (nameof(Reservation.RoomId), F.Room),
        (nameof(Reservation.GuestCount), F.Adults),
        (nameof(Reservation.ChildCount), F.Children),
        (nameof(Reservation.ChildAges), F.ChildAges),
        (nameof(Reservation.TotalPrice), F.TotalPrice),
        (nameof(Reservation.Currency), F.Currency),
        (nameof(Reservation.Status), F.Status),
        (nameof(Reservation.GuestName), F.GuestName),
        (nameof(Reservation.GuestPhone), F.Phone),
        (nameof(Reservation.GuestEmail), F.Email),
        (nameof(Reservation.PassportNumber), F.Passport),
        (nameof(Reservation.Source), F.Source),
        (nameof(Reservation.PaymentMethod), F.PaymentMethod),
        (nameof(Reservation.Notes), F.Notes),
        (nameof(Reservation.AgencyId), F.Agency),
        (nameof(Reservation.InvoiceIssued), F.Invoice),
    ];

    public static void Capture(DbContext db)
    {
        // Başarısız kaydın yeniden denenmesi: önceki denemenin kaydedilmemiş satırları bekleyen değişikliklerden yeniden çıkar.
        foreach (var stale in db.ChangeTracker.Entries<ReservationChange>().Where(e => e.State == EntityState.Added).ToList())
            stale.State = EntityState.Detached;

        var actor = Truncate(ChangeActor.Current, 100);
        var rows = new List<ReservationChange>();

        foreach (var entry in db.ChangeTracker.Entries<Reservation>())
        {
            var r = entry.Entity;
            if (entry.State == EntityState.Added)
            {
                rows.Add(For(r, F.Created, null, r.Source));
            }
            else if (entry.State == EntityState.Modified)
            {
                foreach (var (property, field) in Tracked)
                {
                    var prop = entry.Property(property);
                    if (!prop.IsModified) continue;
                    if (field == F.Passport)
                    {
                        // Şifreli değer: aynı numara yeniden şifrelenmez (ReservationService), farklıysa değişmiştir.
                        if (!Equals(prop.OriginalValue, prop.CurrentValue))
                            rows.Add(For(r, field, Marker(prop.OriginalValue), Marker(prop.CurrentValue)));
                        continue;
                    }

                    // Boş ile null, baştaki/sondaki boşluk değişiklik sayılmaz.
                    var (before, after) = (Raw(prop.OriginalValue), Raw(prop.CurrentValue));
                    if (before == after) continue;
                    // SaaS'ta henüz tarihçe anonimleştirme işi yok: misafirin ham PII'sini
                    // ikinci bir tabloda süresiz kopyalama. Değişim olayı ve yönü yeterli.
                    rows.Add(F.Personal.Contains(field)
                        ? For(r, field, Marker(prop.OriginalValue), Marker(prop.CurrentValue))
                        : For(r, field, before, after));
                }
            }
        }

        // Ek hizmet: rezervasyonla birlikte eklenen/silinenler ayrıca yazılmaz (oluşturma satırı ve silme yeter).
        foreach (var entry in db.ChangeTracker.Entries<ReservationExtraService>())
        {
            var x = entry.Entity;
            var parent = db.ChangeTracker.Entries<Reservation>()
                .FirstOrDefault(e => ReferenceEquals(e.Entity, x.Reservation) || (x.ReservationId != 0 && e.Entity.Id == x.ReservationId));
            if (parent?.State is EntityState.Added or EntityState.Deleted) continue;
            if (entry.State == EntityState.Added)
                rows.Add(Row(x.ReservationId, x.Reservation, F.ExtraAdded, null, x.ExtraServiceName));
            else if (entry.State == EntityState.Deleted)
                rows.Add(Row(x.ReservationId, x.Reservation, F.ExtraRemoved, x.ExtraServiceName, null));
        }

        foreach (var row in rows)
        {
            row.Actor = actor;   // CreatedAt: UpdateTimestamps (kayıttaki tüm satırlara aynı an)
            db.Set<ReservationChange>().Add(row);
        }

        ReservationChange For(Reservation r, string field, string? oldValue, string? newValue) =>
            Row(r.Id, r, field, oldValue, newValue);
    }

    private static ReservationChange Row(int reservationId, Reservation? reservation, string field, string? oldValue, string? newValue)
    {
        var row = new ReservationChange
        {
            Field = field,
            OldValue = Truncate(oldValue, ReservationChange.ValueMaxLength),
            NewValue = Truncate(newValue, ReservationChange.ValueMaxLength)
        };
        // Yeni rezervasyonda kimlik kayıtta oluşur; gezinme özelliğiyle bağlanır.
        if (reservation != null && reservationId == 0) row.Reservation = reservation;
        else row.ReservationId = reservationId;
        return row;
    }

    private static string? Marker(object? value) =>
        value is string s && !string.IsNullOrEmpty(s) ? F.PresentMarker : null;

    private static string? Raw(object? value) => value switch
    {
        null => null,
        string s => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
        DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal m => m.ToString("0.##", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        Enum e => e.ToString(),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? value : value.Length <= max ? value : value[..max];
}

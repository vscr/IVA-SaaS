using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Heritage: panelden tahsilat. Alınan tutar (Reservation.PaidAmount) yalnız defter satırlarıyla değişir;
/// tutar kalan bakiyeyi aşamaz, yanlış satır silinmez, "geri al" ile eksi satır yazılır.
/// </summary>
public interface IPaymentLedgerService
{
    Task<PaymentLedgerDto?> GetAsync(int reservationId);

    /// <param name="date">İşlem günü; boşsa bugün. İleri tarih kabul edilmez.</param>
    /// <param name="actor">Kaydı giren kullanıcının adı.</param>
    Task<(bool Success, string? Error)> CollectAsync(int reservationId, decimal amount, string? method,
        DateTime? date, string? note, string? actor);

    Task<(bool Success, string? Error)> CollectAsync(int reservationId, decimal amount, string? method,
        DateTime? date, string? note, string? actor, long expectedVersion) =>
        throw new NotSupportedException("Sürüm kontrollü tahsilat gerekli.");

    /// <summary>Elle girilmiş bir tahsilatı (ya da önceki kaydı) eksi satırla geri alır.</summary>
    Task<(bool Success, string? Error, int ReservationId)> ReverseAsync(int entryId, string? actor);
}

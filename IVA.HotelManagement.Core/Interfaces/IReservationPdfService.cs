namespace IVA.HotelManagement.Core.Interfaces;

public interface IReservationPdfService
{
    Task<byte[]?> GenerateConfirmationPdfAsync(int reservationId, string lang);
}                       
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage: Jandarma KBS Tesis SOAP servisi (giriş, çıkış, güncelleme).</summary>
public interface IKbsSoapClient
{
    Task<KbsServiceResult> SendEntryAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
        string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default);

    Task<KbsServiceResult> SendExitAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
        string documentNumber, DateTime exitAt, CancellationToken cancellationToken = default);

    Task<KbsServiceResult> SendUpdateAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
        string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default);
}

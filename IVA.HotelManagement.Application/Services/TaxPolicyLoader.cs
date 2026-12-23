using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>Heritage TaxPolicy: otelin vergi ayarını okur; kayıtlı rezervasyonların dökümünü (e-posta/PDF) kurar.</summary>
public static class TaxPolicyLoader
{
    private static readonly string[] Keys = { TaxPolicy.EnabledKey, TaxPolicy.VatRateKey, TaxPolicy.AccommodationRateKey };

    public static async Task<TaxPolicy> LoadAsync(ApplicationDbContext context) =>
        TaxPolicy.FromSettings(await context.SiteSettings.AsNoTracking()
            .Where(s => Keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value));

    /// <summary>Dondurulmuş oranlarla döküm; ek hizmet tutarları kayıttan okunur. Biri dökümsüzse ya da oranlar farklıysa null.</summary>
    public static async Task<TaxBreakdown?> BreakdownAsync(ApplicationDbContext context, IReadOnlyCollection<Reservation> reservations)
    {
        if (reservations.Count == 0 || reservations.Any(r => r.TaxVatRate == null || r.TaxAccommodationRate == null))
            return null;
        var ids = reservations.Select(r => r.Id).ToList();
        var extras = await context.ReservationExtraServices.AsNoTracking()
            .Where(e => ids.Contains(e.ReservationId))
            .GroupBy(e => e.ReservationId)
            .Select(g => new { g.Key, Total = g.Sum(e => e.TotalAmount) })
            .ToDictionaryAsync(x => x.Key, x => x.Total);
        return TaxBreakdown.ForReservations(reservations.Select(r =>
            (r.TaxVatRate, r.TaxAccommodationRate, r.TotalPrice, extras.GetValueOrDefault(r.Id))));
    }
}

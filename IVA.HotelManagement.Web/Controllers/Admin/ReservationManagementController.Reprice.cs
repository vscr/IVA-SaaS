using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

public partial class ReservationManagementController
{
    private const string PanelPriceCurrencyReason = "Fiyat önerisi TL tarifesidir; döviz dönüşümü yapılmaz. Tutarı seçilen para biriminde elle girin.";

    private sealed record PanelPriceQuote(int Nights, decimal RoomPrice, decimal ChildFee,
        decimal TotalPrice, decimal Average, bool Available, List<object> Conflicts, string? BoardName);

    // Yeni form ve düzenleme aynı kapasite, çocuk, plan yüzdesi ve müsaitlik hesabını kullanır.
    private async Task<(PanelPriceQuote? Quote, string? Error)> CalculatePanelPriceAsync(
        int roomId, DateTime checkIn, DateTime checkOut, int guestCount, List<int>? childAges,
        ActiveRatePlan? plan, int? excludeReservationId = null)
    {
        var room = await _roomService.GetRoomDetailAsync(roomId);
        if (room == null || !room.IsActive || guestCount < 1 || guestCount > room.Capacity
            || (childAges?.Count ?? 0) > room.MaxChildren)
            return (null, "Oda kapasitesi aşıldı.");
        var policy = await ChildPolicy.LoadAsync(_settingService);
        var ageError = policy.ValidateAgesTr(childAges, childAges?.Count ?? 0);
        if (ageError != null) return (null, ageError);
        int nights = (checkOut - checkIn).Days;
        decimal childFee = policy.Fee(childAges, room.ExtraGuestPrice, nights);
        decimal roomPrice = await _pricingService.CalculateTotalPriceAsync(roomId, checkIn, checkOut, guestCount);
        if (plan != null)
        {
            roomPrice = RatePlanPricing.Apply(roomPrice, plan.AdjustmentPercent);
            childFee = RatePlanPricing.Apply(childFee, plan.AdjustmentPercent);
        }
        decimal total = roomPrice + childFee;
        decimal average = nights > 0 ? Math.Round(total / nights, 0) : 0;
        // Keep ReservationService unchanged: its repository already supports excluding the edited stay.
        var available = excludeReservationId.HasValue
            ? !await HttpContext.RequestServices.GetRequiredService<IReservationRepository>()
                .HasConflictAsync(roomId, checkIn, checkOut, excludeReservationId)
                && !await HttpContext.RequestServices.GetRequiredService<IBlockedDateService>()
                    .IsRoomBlockedAsync(roomId, checkIn, checkOut)
            : await _reservationService.IsRoomAvailableAsync(roomId, checkIn, checkOut);
        var conflicts = available ? [] : await ConflictingStaysAsync(roomId, checkIn, checkOut, excludeReservationId);
        var boardName = BoardTypes.DescribeTurkish(BoardTypes.Effective(plan?.Board, room.PriceIncludesBreakfast), false);
        return (new(nights, roomPrice, childFee, total, average, available, conflicts, boardName), null);
    }

    private async Task<ReservationRepriceContextDto?> GetRepriceContextAsync(int id)
    {
        var db = HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
        var row = await db.Reservations.AsNoTracking().Include(r => r.ExtraServices)
            .SingleOrDefaultAsync(r => r.Id == id);
        return row == null ? null : new ReservationRepriceContextDto
        {
            Status = row.Status, Currency = row.Currency, Source = row.Source,
            AgencyId = row.AgencyId, ExternalId = row.ExternalId, ImportOwner = row.ImportOwner,
            RatePlanName = row.RatePlanName, TotalPrice = row.TotalPrice, PaidAmount = row.PaidAmount,
            ExtraServices = row.ExtraServices.Select(e => new ReservationExtraServiceLineDto
            {
                Name = e.ExtraServiceName, PricingType = e.PricingType, UnitPrice = e.Price,
                TotalAmount = e.TotalAmount
            }).ToList()
        };
    }

    [HttpGet("RepriceSuggestion/{id}")]
    [RequirePermission("reservations.edit")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> RepriceSuggestion(int id, int roomId, DateTime checkIn, DateTime checkOut,
        int guestCount = 1, List<int>? childAges = null)
    {
        var current = await GetRepriceContextAsync(id);
        if (current == null) return NotFound();

        IActionResult Result(string? reason, bool success = true, PanelPriceQuote? quote = null, string? planName = null)
        {
            var extras = quote == null ? 0 : current.ExtraServices.Sum(e =>
                ExtraServicePrice.StayAmount(e.PricingType, e.UnitPrice, guestCount, quote.Nights));
            return Json(new { success, eligible = quote != null, reason,
                totalPrice = quote == null ? (decimal?)null : quote.TotalPrice + extras,
                currentTotal = current.TotalPrice, paidAmount = current.PaidAmount,
                roomPrice = quote?.RoomPrice, childFee = quote?.ChildFee, extrasTotal = extras,
                ratePlanName = planName, available = quote?.Available ?? false, conflicts = quote?.Conflicts ?? [] });
        }

        if (current.Status is ReservationStatus.Cancelled or ReservationStatus.CheckedOut) return Result(null);
        if (current.Currency != "TL") return Result(PanelPriceCurrencyReason);
        if (current.AgencyId != null || current.Source == ReservationSources.Agency)
            return Result("Acente rezervasyonu; fiyat acente anlaşmasından gelir.");
        if ((!string.IsNullOrWhiteSpace(current.ExternalId) && !ReservationGroupKey.IsGroup(current.ExternalId))
            || ReservationPlanText.OriginOf(current.Source, null, null, current.ImportOwner) == ReservationPriceOrigin.Channel)
            return Result("Kanal rezervasyonu; fiyat kanaldan gelir.");

        ActiveRatePlan? plan = null;
        if (!string.IsNullOrWhiteSpace(current.RatePlanName))
        {
            plan = _ratePlans == null ? null : (await _ratePlans.GetActiveAsync())
                .FirstOrDefault(p => string.Equals(p.Name, current.RatePlanName, StringComparison.Ordinal));
            if (plan == null) return Result("Fiyat planı artık sunulmuyor; tutarı elle girin.");
        }
        if (!ModelState.IsValid || checkIn == default || checkOut == default
            || checkIn.TimeOfDay != TimeSpan.Zero || checkOut.TimeOfDay != TimeSpan.Zero)
            return Result("Geçersiz tarih.", false);
        if (checkIn >= checkOut) return Result(CheckOutBeforeCheckInMessage, false);

        var (quote, error) = await CalculatePanelPriceAsync(roomId, checkIn, checkOut, guestCount, childAges, plan, id);
        return quote == null ? Result(error, false) : Result(null, quote: quote, planName: plan?.Name ?? "Standart");
    }
}

using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Application.Services;

/// <summary>"Fiyatı dene" kutusunun girdisi: hedef (<see cref="PricingTarget.Key"/>), giriş, gece, yetişkin, fiyat seçeneği (boş = Standart).</summary>
public sealed record PriceCheckRequest(string? Target, DateTime? CheckIn, int Nights = 1, int Adults = 2, int? RatePlanId = null);

/// <summary>Bir satırlık gece özeti: aynı fiyat ve sezondaki geceler ("2 gece × ₺1.500 · temel fiyat").</summary>
public sealed record PriceCheckNightLine(int Nights, decimal Price, bool IsSeason, string? SeasonName)
{
    public decimal Subtotal => Nights * Price;
}

/// <summary>
/// "Fiyatı dene" sonucu. <see cref="Total"/> misafir sitesinin teklifinin (ReservationService.QuoteAsync) toplamıdır; kırılım
/// aynı hesabın ara değerleridir: oda bedeli = geceler + ekstra kişi (RoomPricingService.CalculateBreakdownAsync), fiyat
/// seçeneği farkı = teklifin oda bedeli − oda bedeli. Uygun değilse <see cref="Error"/> misafirin göreceği nedendir.
/// </summary>
public sealed class PriceCheckResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public PricingTarget? Target { get; init; }
    public DateTime CheckIn { get; init; }
    public DateTime CheckOut { get; init; }
    public int Nights { get; init; }
    public int Adults { get; init; }
    public RoomPriceBreakdown? Breakdown { get; init; }
    public IReadOnlyList<PriceCheckNightLine> NightLines { get; init; } = [];
    public string? PlanName { get; init; }
    public decimal PlanPercent { get; init; }
    public decimal PlanDifference { get; init; }
    public string MealText { get; init; } = "";
    public decimal Total { get; init; }
    public decimal PerNight => Nights > 0 ? decimal.Round(Total / Nights, 2) : 0;

    public static PriceCheckResult Fail(string error, PricingTarget? target = null) => new() { Success = false, Error = error, Target = target };
}

/// <summary>
/// Sezon ve takvim sayfasındaki "Fiyatı dene" (22.11.2026, fiyat sadeleştirme 2. aşama). Hesabı YENİDEN YAZMAZ: toplamı ve
/// uygunluğu misafir oda sayfasının kullandığı teklif (<see cref="IReservationService.QuoteAsync"/>, RoomController.StayQuote ile
/// aynı istek: Direct kaynak, çocuksuz, plan isteğe bağlı) verir; kırılım oda bedelinin aynı servisteki ara değerleridir.
/// Hiçbir şey yazmaz (teklif kilit almaz, kayıt yapmaz). Oda tipinde tipin ilk müsait odası (oda koduna göre) hesaplanır.
/// </summary>
public sealed class PriceCheckService
{
    public const int MaxNights = 60;

    private readonly IReservationService _reservations;
    private readonly IRoomPricingService _pricing;

    public PriceCheckService(IReservationService reservations, IRoomPricingService pricing)
    {
        _reservations = reservations;
        _pricing = pricing;
    }

    public async Task<PriceCheckResult> CheckAsync(PriceCheckRequest request, IReadOnlyList<PricingTarget> targets,
        IReadOnlyList<ActiveRatePlan> plans)
    {
        var target = targets.FirstOrDefault(t => t.Key == request.Target);
        if (target == null) return PriceCheckResult.Fail("Oda tipi ya da oda seçin.");
        if (request.CheckIn is not { } checkInValue) return PriceCheckResult.Fail("Giriş tarihini seçin.", target);
        if (request.Nights is < 1 or > MaxNights) return PriceCheckResult.Fail($"Gece sayısı 1 ile {MaxNights} arasında olmalı.", target);
        if (request.Adults is < 1 or > 20) return PriceCheckResult.Fail("Yetişkin sayısı geçerli olmalı.", target);
        var plan = request.RatePlanId is > 0 ? plans.FirstOrDefault(p => p.Id == request.RatePlanId) : null;
        if (request.RatePlanId is > 0 && plan == null) return PriceCheckResult.Fail("Seçilen fiyat seçeneği artık sunulmuyor.", target);

        var checkIn = checkInValue.Date;
        var checkOut = checkIn.AddDays(request.Nights);
        BookingQuoteDto? first = null;
        foreach (var roomId in target.RoomIds)
        {
            // Misafir oda sayfasının teklifiyle (RoomController.QuoteStayAsync) aynı istek.
            var quote = await _reservations.QuoteAsync(new[]
            {
                new ReservationCreateDto
                {
                    RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkOut, GuestCount = request.Adults,
                    ChildCount = 0, ChildAges = [], RatePlanId = plan?.Id, Source = ReservationSources.Direct
                }
            });
            first ??= quote;
            if (!quote.Success) continue;

            var line = quote.Rooms[0];
            var breakdown = await _pricing.CalculateBreakdownAsync(roomId, checkIn, checkOut, request.Adults);
            if (breakdown == null) continue;
            return new PriceCheckResult
            {
                Success = true, Target = target, CheckIn = checkIn, CheckOut = checkOut, Nights = request.Nights, Adults = request.Adults,
                Breakdown = breakdown, NightLines = Lines(breakdown.Nights),
                PlanName = line.RatePlan?.Name, PlanPercent = line.RatePlan?.AdjustmentPercent ?? 0,
                PlanDifference = line.RoomPrice - breakdown.Total,
                MealText = RatePlanSummary.MealText(line.Board, breakdown.PriceIncludesBreakfast),
                Total = quote.Total
            };
        }
        return PriceCheckResult.Fail(first?.Error ?? "Bu tarihler için fiyat hesaplanamadı.", target);
    }

    // Ardışık aynı fiyat ve sezondaki geceler tek satır.
    private static List<PriceCheckNightLine> Lines(IReadOnlyList<RoomPriceNight> nights)
    {
        var lines = new List<PriceCheckNightLine>();
        foreach (var night in nights)
        {
            var last = lines.Count > 0 ? lines[^1] : null;
            if (last != null && last.Price == night.Price && last.IsSeason == night.IsSeason && last.SeasonName == night.SeasonName)
                lines[^1] = last with { Nights = last.Nights + 1 };
            else
                lines.Add(new PriceCheckNightLine(1, night.Price, night.IsSeason, night.SeasonName));
        }
        return lines;
    }
}

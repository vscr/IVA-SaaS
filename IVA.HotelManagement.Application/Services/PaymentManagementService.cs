using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Globalization;
using Serilog.Context;

namespace IVA.HotelManagement.Application.Services;

public partial class PaymentManagementService : IPaymentManagementService
{
    private readonly ApplicationDbContext _context;
    private readonly IPaymentServiceFactory _paymentFactory;
    private readonly ILogger<PaymentManagementService> _logger;
    private readonly TenantAvailabilityCache _availabilityCache;
    private readonly NotificationOutboxService _outbox;

    public PaymentManagementService(
        ApplicationDbContext context,
        IPaymentServiceFactory paymentFactory,
        ILogger<PaymentManagementService> logger, TenantAvailabilityCache availabilityCache,
        NotificationOutboxService outbox)
    {
        _context = context;
        _paymentFactory = paymentFactory;
        _logger = logger;
        _availabilityCache = availabilityCache;
        _outbox = outbox;
    }

    private static bool IsCancelRequest(string type) =>
        string.Equals(type, "Cancel", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeRefundType(string type) =>
        IsCancelRequest(type) ? "Cancel" : "Refund";

    private static string NormalizeReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "OTHER" : reason.Trim();

    private static string CreateRefundConversationId(int paymentId) =>
        $"REF-{paymentId}-{Guid.NewGuid():N}".Substring(0, 32);

    // ₺1 altındaki kalan "ödenecek tutar" sayılmaz (Heritage MinPayableAmount).
    private const decimal MinPayableAmount = 1m;

    private static bool IsPayableStatus(ReservationStatus status) =>
        status is ReservationStatus.Pending or ReservationStatus.Confirmed or ReservationStatus.CheckedIn;

    private static bool IsGroupReservation(Reservation reservation) =>
        reservation.ExternalId?.StartsWith(ReservationGroupKey.Prefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Ödemeye açık odalar (Heritage, 09.10.2026 satış 5b): Beklemede + Kesinleşti + Giriş yaptı. Kapora sonrası rezervasyon
    /// kesinleşir; kalan bakiye de online ödenebilir. Grupta grubun ödemeye açık tüm odaları, Id sırasıyla.
    /// </summary>
    private async Task<List<Reservation>> GetPaymentTargetsAsync(Reservation reservation)
    {
        if (!IsGroupReservation(reservation))
            return IsPayableStatus(reservation.Status) ? new List<Reservation> { reservation } : new List<Reservation>();
        return await _context.Reservations
            .Where(r => r.ExternalId == reservation.ExternalId
                && (r.Status == ReservationStatus.Pending || r.Status == ReservationStatus.Confirmed || r.Status == ReservationStatus.CheckedIn))
            .OrderBy(r => r.Id)
            .ToListAsync();
    }

    private static List<PrepaymentDeposit.Row> DepositRows(IEnumerable<Reservation> targets) =>
        targets.Select(r => new PrepaymentDeposit.Row(
            r.Status == ReservationStatus.Pending, r.PaidAmount, r.TotalPrice, r.PrepaymentAmount)).ToList();

    // ===== ÖDEME PLANI (özet + başlatma ortak; Heritage) =====
    // Ödeme bağlantısı önce özet sayfasını gösterir (QuotePaymentAsync, yan etkisiz); sağlayıcı oturumu yalnız misafir
    // "Ödemeye geç" deyince açılır (StartPaymentAsync). İkisi aynı hesabı kullanır ki özette görülen tutarla çekilen
    // tutar ayrışmasın.
    // mode "full": ödemeye açık odaların kalanının tamamı. mode "deposit": rezervasyonda dondurulan ön ödeme
    // (PrepaymentDeposit; yalnız tüm odalar beklemedeyken, ödenen kısım düşülerek). "Kapora" bağlantısı hiçbir zaman
    // sessizce tam tutara dönüşmez: kapora artık geçerli değilse reddedilir.
    private sealed class PaymentPlan
    {
        public string? Error { get; init; }
        public Reservation Reservation { get; init; } = null!;
        public List<Reservation> Targets { get; init; } = new();
        public decimal Remaining { get; init; }
        public decimal Amount { get; init; }
        public decimal AmountTry { get; init; }
        public decimal RateToTry { get; init; } = 1m;
        public string Currency { get; init; } = "TRY";
        public bool IsDeposit { get; init; }

        public static PaymentPlan Fail(string error) => new() { Error = error };
    }

    private async Task<PaymentPlan> BuildPaymentPlanAsync(int reservationId, string? mode, decimal? customAmount = null, string currency = "TRY")
    {
        var isDeposit = string.Equals(mode, "deposit", StringComparison.OrdinalIgnoreCase);
        if (!isDeposit && !string.Equals(mode ?? "full", "full", StringComparison.OrdinalIgnoreCase))
            return PaymentPlan.Fail("Geçersiz ödeme bağlantısı.");
        if (customAmount.HasValue && (isDeposit || customAmount.Value < MinPayableAmount || customAmount.Value > 100_000_000m
            || decimal.Round(customAmount.Value, 2) != customAmount.Value))
            return PaymentPlan.Fail("Geçersiz özel ödeme tutarı.");

        var reservation = await _context.Reservations
            .Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == reservationId);

        if (reservation == null || reservation.Currency is not ("TL" or "TRY"))
        {
            _logger.LogWarning("Ödeme başlatılamadı: Rezervasyon bulunamadı. ReservationId={ReservationId}", reservationId);
            return PaymentPlan.Fail("Rezervasyon bulunamadı.");
        }
        // İptal edilmiş / çıkış yapmış rezervasyona eski sekmeden ödeme başlatılamaz.
        if (!IsPayableStatus(reservation.Status))
            return PaymentPlan.Fail("Bu rezervasyon artık ödemeye açık değil.");

        var targets = await GetPaymentTargetsAsync(reservation);
        if (targets.Any(r => r.Currency is not ("TL" or "TRY") || r.PaidAmount > r.TotalPrice))
            return PaymentPlan.Fail("Grup rezervasyonunun para birimi veya bakiyesi uygun değil.");

        // Doğrulanmış ama rezervasyona uygulanamamış tahsilat varken yeni ödeme açılmaz: önce mutabakat.
        var targetIds = targets.Select(r => r.Id).ToList();
        // Sonuçlanmamış iade varken de (satış 5c) bakiye belirsiz: kalan için yeni tahsilat açılmaz.
        if (await _context.Payments.AnyAsync(p => targetIds.Contains(p.ReservationId) && (p.Status == "ReviewRequired"
            || p.Status == RefundStates.PaymentRefundUnknown || p.Status == RefundStates.PaymentRefunding)))
            return PaymentPlan.Fail("Bu rezervasyon için ödeme incelemesi sürüyor. Lütfen yeniden ödemeden önce otelle iletişime geçin.");

        var remaining = targets.Sum(r => Math.Max(0, r.TotalPrice - r.PaidAmount));
        if (remaining < MinPayableAmount)
        {
            _logger.LogWarning("Ödeme başlatılamadı: Ödenecek tutar yok. ReservationId={ReservationId}, Remaining={Remaining}",
                reservationId, remaining);
            return PaymentPlan.Fail("Bu rezervasyon için ödenecek tutar yok.");
        }

        currency = string.IsNullOrWhiteSpace(currency) ? "TRY" : currency.Trim().ToUpperInvariant();
        if (currency != "TRY" && _paymentFactory.GetActiveProvider().ProviderName == "NestPay")
            return PaymentPlan.Fail("NestPay yalnız TRY ödemeyi destekliyor. Dövizle ödeme için iyzico gerekir.");
        if (currency is not ("TRY" or "USD" or "EUR"))
            return PaymentPlan.Fail("Seçilen para birimi kullanılamıyor.");
        var rateToTry = 1m;
        if (currency != "TRY")
        {
            // Açık/kapalı kararı girişlerde verilir (IOnlinePaymentAvailability); burada yalnız kurun geçerliliği denetlenir.
            var settings = await _context.SiteSettings.Where(s => s.Key == "exchange_rate_usd" || s.Key == "exchange_rate_eur")
                .ToDictionaryAsync(s => s.Key, s => s.Value);
            if (!decimal.TryParse(settings.GetValueOrDefault(currency == "USD" ? "exchange_rate_usd" : "exchange_rate_eur"),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var tryToCurrency)
                || tryToCurrency <= 0.000001m || tryToCurrency > 100m)
                return PaymentPlan.Fail("Seçilen para birimiyle ödeme şu anda kullanılamıyor.");
            rateToTry = decimal.Round(1m / tryToCurrency, 8);
            if (rateToTry <= 0 || rateToTry > 1_000_000m)
                return PaymentPlan.Fail("Seçilen para birimiyle ödeme şu anda kullanılamıyor.");
        }

        var amountTry = remaining;
        if (isDeposit)
        {
            // Kısmi ödemeden sonra kapora bağlantısı ön ödemenin kalan açığını çeker (B4); onaylanmış odada geçersizdir.
            if (targets.Any(r => r.Status != ReservationStatus.Pending))
                return PaymentPlan.Fail("Ön ödeme bağlantısı artık geçerli değil. Kalan tutarı ödeyebilirsiniz.");
            amountTry = PrepaymentDeposit.For(DepositRows(targets));
            if (amountTry == 0)
                return PaymentPlan.Fail("Bu rezervasyon için ayrı bir ön ödeme bulunmuyor.");
        }
        if (customAmount.HasValue)
        {
            amountTry = decimal.Round(customAmount.Value * rateToTry, 2);
            if (amountTry < MinPayableAmount || amountTry > remaining)
                return PaymentPlan.Fail("Ödeme bağlantısındaki tutar kalan bakiyeyi aşıyor. Lütfen yeni bağlantı isteyin.");
            // Ürün kararı 04.11.2026 (online ödeme testi B4): online ödeme parça parça alınmaz; yalnız ön ödeme (onay
            // bekleyen, ön ödemeli rezervasyonda) ya da kalanın tamamı, tek seferde. Panel artık özel tutarlı bağlantı
            // üretmez; daha önce üretilmiş imzalı bağlantı yalnız tutarı bu ikisinden birine eşitse kabul edilir (kur
            // yuvarlaması için ₺1 altı fark). Panelden elle tahsilat bu kuralın dışındadır.
            var depositNow = PrepaymentDeposit.For(DepositRows(targets));
            if (remaining - amountTry >= MinPayableAmount
                && !(depositNow > 0 && Math.Abs(depositNow - amountTry) < MinPayableAmount))
                return PaymentPlan.Fail("Bu ödeme bağlantısı artık geçerli değil: online ödeme yalnız ön ödeme ya da kalan tutarın tamamı ile alınır. Lütfen otelden yeni bir bağlantı isteyin.");
        }
        var amount = customAmount ?? (currency == "TRY" ? amountTry : decimal.Round(amountTry / rateToTry, 2));
        if (!customAmount.HasValue && currency != "TRY" && decimal.Round(amount * rateToTry, 2) > remaining)
            amount -= 0.01m;
        if (amount < 1m || decimal.Round(amount * rateToTry, 2) > remaining)
            return PaymentPlan.Fail("Kur yuvarlamasıyla ödeme tutarı kalan bakiyeyi aşıyor.");
        if (!customAmount.HasValue && amountTry - decimal.Round(amount * rateToTry, 2) >= MinPayableAmount)
            return PaymentPlan.Fail("Kur yuvarlaması bu ödeme tutarı için uygun değil; TRY ile ödeyin.");

        return new PaymentPlan
        {
            Reservation = reservation,
            Targets = targets,
            Remaining = remaining,
            Amount = amount,
            AmountTry = amountTry,
            RateToTry = rateToTry,
            Currency = currency,
            IsDeposit = isDeposit
        };
    }

    public async Task<PaymentQuoteDto> QuotePaymentAsync(int reservationId, string mode = "full", decimal? customAmount = null, string currency = "TRY")
    {
        var plan = await BuildPaymentPlanAsync(reservationId, mode, customAmount, currency);
        if (plan.Error != null)
            return new PaymentQuoteDto { Success = false, ErrorMessage = plan.Error, ReservationId = reservationId };

        var r = plan.Reservation;
        return new PaymentQuoteDto
        {
            Success = true,
            ReservationId = reservationId,
            GuestName = r.GuestName,
            RoomLabel = IsGroupReservation(r) ? null : r.Room?.Name,
            RoomCount = plan.Targets.Count,
            CheckInDate = r.CheckInDate,
            CheckOutDate = r.CheckOutDate,
            Kind = customAmount.HasValue ? "custom" : plan.IsDeposit ? "deposit" : "full",
            ChargeAmount = plan.Amount,
            Currency = plan.Currency,
            ChargeAmountTry = plan.AmountTry,
            TotalAmountTry = plan.Targets.Sum(t => t.TotalPrice),
            PaidAmountTry = plan.Targets.Sum(t => t.PaidAmount),
            RemainingAmountTry = plan.Remaining
        };
    }

    // ===== ÖDEME BAŞLAT =====
    public async Task<PaymentInitResultDto> StartPaymentAsync(int reservationId, string baseUrl, string ipAddress, string lang, string mode = "full", decimal? customAmount = null, string currency = "TRY")
    {
        var conversationId = Guid.NewGuid().ToString("N");
        lang = lang is "tr" or "en" or "ar" ? lang : "tr";

        using (LogContext.PushProperty("ConversationId", conversationId))
        {
            _logger.LogInformation("Ödeme başlatılıyor. ReservationId={ReservationId}, IP={IpAddress}, Lang={Lang}, Mode={Mode}",
                reservationId, ipAddress, lang, mode);

            var provider = _paymentFactory.GetActiveProvider();
            if (!provider.IsConfigured)
            {
                _logger.LogWarning("Ödeme sağlayıcısı yapılandırılmamış: {Provider}", provider.ProviderName);
                return new PaymentInitResultDto { Success = false, ErrorMessage = "Online ödeme şu anda kullanılamıyor. Lütfen otelle iletişime geçin." };
            }

            var plan = await BuildPaymentPlanAsync(reservationId, mode, customAmount, currency);
            if (plan.Error != null)
                return new PaymentInitResultDto { Success = false, ErrorMessage = plan.Error };
            var reservation = plan.Reservation;
            var amount = plan.Amount;
            var isDeposit = plan.IsDeposit;

            _logger.LogInformation("Ödeme sağlayıcısı: {Provider}, Tutar: {Amount}", provider.ProviderName, amount);

            var nameParts = (reservation.GuestName ?? "Misafir").Split(' ', 2);
            var firstName = nameParts[0];
            var lastName = nameParts.Length > 1 ? nameParts[1] : "Misafir";

            var request = new PaymentRequestDto
            {
                Locale = lang == "en" ? "en" : (lang == "ar" ? "en" : "tr"),
                ReservationId = reservationId,
                ConversationId = conversationId,
                Amount = amount,
                Currency = plan.Currency,
                BuyerName = firstName,
                BuyerSurname = lastName,
                BuyerEmail = string.IsNullOrEmpty(reservation.GuestEmail) ? "misafir@ivahotel.com" : reservation.GuestEmail,
                BuyerPhone = string.IsNullOrEmpty(reservation.GuestPhone) ? "+905555555555" : reservation.GuestPhone,
                BuyerAddress = "Adres bilgisi yok",
                BuyerCity = "Izmir",
                CallbackUrl = $"{baseUrl}{(provider.CheckoutKind == PaymentCheckoutKind.RedirectPost ? "/Payment/Callback/NestPay" : "/Reservation/PaymentCallback")}?cid={conversationId}&lang={lang}",
                ItemName = (isDeposit ? "Ön Ödeme — " : "") + (IsGroupReservation(reservation)
                    ? $"Grup Rezervasyon {reservation.ExternalId} - {reservation.CheckInDate:dd.MM.yyyy} / {reservation.CheckOutDate:dd.MM.yyyy}"
                    : $"{reservation.Room.Name} - {reservation.CheckInDate:dd.MM.yyyy} / {reservation.CheckOutDate:dd.MM.yyyy}"),
                IpAddress = ipAddress
            };

            var result = await provider.InitializeAsync(request);

            if (result.Success && (string.IsNullOrWhiteSpace(result.Token) || result.Token.Length > 2048))
                result = new PaymentInitResultDto { ErrorMessage = "Ödeme oturumu oluşturulamadı." };
            _logger.LogInformation("InitializeAsync sonucu: Success={Success}", result.Success);

            var payment = new Payment
            {
                ReservationId = reservationId,
                Provider = provider.ProviderName,
                ProviderAccountRef = provider.AccountRef,
                ConversationId = conversationId,
                CheckoutTokenHash = result.Success ? PaymentVerification.HashToken(result.Token!) : null,
                Amount = amount,
                Currency = plan.Currency,
                ExchangeRateToTry = plan.RateToTry,
                Status = result.Success ? "Pending" : "Failed",
                ErrorMessage = result.ErrorMessage
            };

            async Task SaveAttemptAsync()
            {
                _context.Payments.Add(payment);
                await _context.SaveChangesAsync();
            }

            // A Channex modification can commit while the payment provider creates its session.
            // Serialize publication of that session with the room move and verify the original quote.
            if (result.Success && reservation.ExternalId?.StartsWith("channex:", StringComparison.Ordinal) == true)
            {
                var saved = await RoomAllocationLock.RunAsync(_context, new[] { reservation.RoomId }, async () =>
                {
                    if (!await _context.Reservations.AnyAsync(r => r.Id == reservationId
                        && r.RoomId == reservation.RoomId && r.CheckInDate == reservation.CheckInDate
                        && r.CheckOutDate == reservation.CheckOutDate && r.Status == reservation.Status
                        && r.Currency == reservation.Currency && r.TotalPrice == reservation.TotalPrice
                        && r.PaidAmount == reservation.PaidAmount))
                        return false;
                    await SaveAttemptAsync();
                    return true;
                });
                if (!saved)
                    return new PaymentInitResultDto { ErrorMessage = "Rezervasyon değişti. Güncel ödeme tutarıyla tekrar deneyin." };
            }
            else
            {
                await SaveAttemptAsync();
            }

            _logger.LogInformation("Payment kaydı oluşturuldu. PaymentId={PaymentId}, Status={Status}", payment.Id, payment.Status);

            return result;
        }
    }

    public async Task<(bool Success, string? ErrorMessage, int ReservationId, string? AccessToken)> CompletePaymentAsync(string token, string conversationId)
    {
        var result = await CompletePaymentCoreAsync(token, conversationId);
        if (result.ReservationId == 0)
            return (result.Success, result.ErrorMessage, 0, null);
        // A non-zero id means the provider token matched the stored checkout binding (the payer came through a
        // token-protected checkout page), so the browser redirect may carry the reservation's guest link token.
        var accessToken = await _context.Reservations.AsNoTracking().Where(r => r.Id == result.ReservationId)
            .Select(r => r.GuestAccessToken).SingleOrDefaultAsync();
        return (result.Success, result.ErrorMessage, result.ReservationId, accessToken);
    }

    // Host context narrows the lookup; only a persisted token binding identifies a payment.
    // No global filter bypass or caller-supplied tenant id is used.
    private async Task<(bool Success, string? ErrorMessage, int ReservationId, string? ExtraIds)> CompletePaymentCoreAsync(string token, string conversationId)
    {
        if (_context.CurrentTenantId == Guid.Empty || string.IsNullOrWhiteSpace(conversationId)
            || conversationId.Length > 100 || string.IsNullOrWhiteSpace(token) || token.Length > 2048)
            return (false, "Ödeme bildirimi doğrulanamadı.", 0, null);

        var payment = await _context.Payments.SingleOrDefaultAsync(p => p.ConversationId == conversationId);
        if (payment == null || !PaymentVerification.MatchesToken(payment.CheckoutTokenHash, token))
            return (false, "Ödeme bildirimi doğrulanamadı.", 0, null);
        if (payment.Status == "Success") return await CompletedResult(payment);
        if (payment.Status != "Pending") return (false, "Ödeme işleme alınamıyor.", payment.ReservationId, null);

        var provider = _paymentFactory.GetProviderFor(payment.ProviderAccountRef);
        if (provider.ProviderName != payment.Provider)
            return (false, "Ödeme sağlayıcısı değişmiş; işlem kontrol edilmeli.", payment.ReservationId, null);
        PaymentResultDto result;
        try { result = await provider.VerifyAsync(token); }
        catch (Exception ex)
        {
            _logger.LogWarning("Ödeme sorgusu tamamlanamadı. PaymentId={PaymentId}, ErrorType={ErrorType}", payment.Id, ex.GetType().Name);
            return (false, "Ödeme sorgusu tamamlanamadı; tekrar deneyin.", payment.ReservationId, null);
        }
        // Untrusted, incomplete, fraud-review or failed retrievals never poison a pending attempt.
        if (!result.SignatureVerified || !result.Success || result.Token != token
            || result.BasketId != payment.ConversationId || result.Currency != payment.Currency
            || result.BasketAmount != payment.Amount || result.PaidAmount < payment.Amount
            || string.IsNullOrWhiteSpace(result.ProviderTransactionId) || result.ProviderTransactionId.Length > 100)
            return (false, "Ödeme sonucu kayıtla eşleşmedi veya henüz onaylanmadı.", payment.ReservationId, null);

        if (await _context.Payments.AnyAsync(p => p.Id != payment.Id && p.Provider == payment.Provider
            && p.ProviderTransactionId == result.ProviderTransactionId))
            return (false, "Sağlayıcı işlemi daha önce kaydedilmiş.", payment.ReservationId, null);

        return await ApplyVerifiedPaymentAsync(payment, result, PaymentLedger.OnlineActor);
    }

    // Callback and operator requery credit the same basket amount, ledger and durable outbox.
    private async Task<(bool Success, string? ErrorMessage, int ReservationId, string? ExtraIds)> ApplyVerifiedPaymentAsync(
        Payment payment, PaymentResultDto result, string actor, IReadOnlyCollection<int>? allowedReservationIds = null)
    {
        var reservation = await _context.Reservations.SingleOrDefaultAsync(r => r.Id == payment.ReservationId);
        if (reservation == null) return (false, "Rezervasyon bulunamadı.", 0, null);
        var isGroup = IsGroupReservation(reservation);
        // Ödemeye açık odalar başlatmadakiyle aynı küme (Beklemede + Kesinleşti + Giriş yaptı). Tutar tam kalan ya da
        // kapora olabilir; güncel kalanı aşan (araya başka tahsilat girmiş) ya da kapanmış rezervasyona gelen doğrulanmış
        // tahsilat rezervasyona yazılmaz, incelemeye alınır.
        var targets = await GetPaymentTargetsAsync(reservation);
        if (allowedReservationIds != null && targets.Any(r => !allowedReservationIds.Contains(r.Id)))
            return await RequireReview(payment.Id, result);
        var payable = targets.Where(r => r.TotalPrice - r.PaidAmount > 0).ToList();
        if (!IsPayableStatus(reservation.Status) || payable.Count == 0
            || payable.Any(r => r.Currency is not ("TL" or "TRY"))
            || payment.ExchangeRateToTry <= 0
            || payable.Sum(r => r.TotalPrice - r.PaidAmount) + MinPayableAmount
                < decimal.Round(payment.Amount * payment.ExchangeRateToTry, 2))
        {
            var stored = await _context.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id);
            if (stored.Status == "Success") return await CompletedResult(stored);
            return await RequireReview(payment.Id, result);
        }

        var wasNotCreditCard = reservation.PaymentMethod != Core.Enums.PaymentMethods.CreditCard;
        var confirmedNow = false;
        // Apply the basket amount, not installment financing fees. Grupta tutar odaların kalanına orantılı paylaştırılır
        // (Heritage); payların toplamı ödemeye eşittir. Her odanın aldığı tutar bu ödemeye bağlı bir tahsilat satırıdır.
        var currentRemaining = payable.Sum(r => r.TotalPrice - r.PaidAmount);
        var paidTry = decimal.Round(payment.Amount * payment.ExchangeRateToTry, 2);
        // Döviz kuruş farkı ₺1 altında ise kalan bakiyeyi kapat; kalan güncel bakiyeyi aşma.
        var amountToApply = Math.Min(paidTry, currentRemaining);
        if (currentRemaining - amountToApply < MinPayableAmount) amountToApply = currentRemaining;
        var shares = PaymentAllocation.Split(amountToApply, payable.Select(r => r.TotalPrice - r.PaidAmount).ToList());
        for (var i = 0; i < payable.Count; i++)
        {
            var item = payable[i];
            var paidBefore = item.PaidAmount;
            item.PaidAmount += shares[i];
            PaymentLedger.Track(_context, item, paidBefore, PaymentEntryKind.Collection, Core.Enums.PaymentMethods.CreditCard,
                actor, payment.Id);
        }
        // Ürün kararı (04.11.2026, B4): beklemedeki odalar yalnız ödenen toplam dondurulan ön ödemeye ulaşınca otomatik
        // onaylanır; ön ödeme 0 ise her tahsilat onaylar (eski davranış). Online ödeme planı yalnız ön ödemeyi ya da
        // kalanın tamamını açar; bu denetim plan ile tahsilat arasında bakiye değişirse (ör. elle iade) rezervasyonu
        // eksik ön ödemeyle onaylamaz. Eksik kalan rezervasyon "Onay bekliyor"da kalır; panelden elle onay her zaman açıktır.
        var depositCovered = PrepaymentDeposit.Covered(DepositRows(targets.Where(r => r.Status == Core.Enums.ReservationStatus.Pending)));
        foreach (var item in payable)
        {
            if (item.Status == Core.Enums.ReservationStatus.Pending && depositCovered)
            {
                item.Status = Core.Enums.ReservationStatus.Confirmed;
                confirmedNow = true;
            }
            if (item.Status != Core.Enums.ReservationStatus.Pending)
                item.PaymentMethod = Core.Enums.PaymentMethods.CreditCard;
        }
        payment.Status = "Success";
        payment.ProviderTransactionId = result.ProviderTransactionId;
        payment.ProviderPaymentTransactionId = result.ProviderPaymentTransactionId;
        payment.ErrorMessage = null;
        if (payment.Provider == "NestPay") payment.RawResponse = result.RawResponse;

        // Durable delivery: enqueue the confirmation in the SAME transaction as the credit, so a crash
        // after commit cannot lose it. A duplicate callback returns the stored outcome before reaching
        // here, so the payment-scoped idempotency key is written exactly once. The outbox worker sends it.
        // Zaten kesinleşmiş rezervasyonun kalan ödemesi "güncelleme" e-postasıdır.
        var isUpdate = wasNotCreditCard || !confirmedNow;
        if (isGroup)
            _outbox.Enqueue(NotificationOutboxKind.GroupReservation, $"payment-confirmation:{payment.Id}",
                new GroupReservationPayload(payable.Select(r => r.Id).ToList(), null, isUpdate));
        else
            _outbox.Enqueue(NotificationOutboxKind.NewReservation, $"payment-confirmation:{payment.Id}",
                new NewReservationPayload(payment.ReservationId, null, isUpdate));

        try { await _context.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            // SQL SaveChanges rolls the entire write back. A duplicate returns the stored outcome.
            _context.ChangeTracker.Clear();
            var completed = await _context.Payments.SingleAsync(p => p.Id == payment.Id);
            if (completed.Status == "Success") return await CompletedResult(completed);
            return await RequireReview(payment.Id, result);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // PostgreSQL unique-violation (SQLSTATE 23505): the provider transaction id was already recorded.
            _context.ChangeTracker.Clear();
            var completed = await _context.Payments.SingleAsync(p => p.Id == payment.Id);
            if (completed.Status == "Success") return await CompletedResult(completed);
            return (false, "Sağlayıcı işlemi daha önce kaydedilmiş.", payment.ReservationId, null);
        }

        foreach (var item in payable) _availabilityCache.Invalidate(item.RoomId, item.CheckInDate, item.CheckOutDate);
        // Confirmation already committed to the notification outbox above; the worker delivers it.
        return await CompletedResult(payment);
    }

    private async Task<(bool Success, string? ErrorMessage, int ReservationId, string? ExtraIds)> RequireReview(int paymentId, PaymentResultDto result)
    {
        // Verified money may have arrived after cancellation or another attempt. Keep a durable record,
        // without reviving the reservation or crediting it twice. Reconciliation is an operator action.
        _context.ChangeTracker.Clear();
        var payment = await _context.Payments.SingleAsync(p => p.Id == paymentId);
        if (payment.Status == "Success") return await CompletedResult(payment);
        if (payment.Status == "Pending")
        {
            payment.Status = "ReviewRequired";
            if (payment.Provider == "NestPay") payment.RawResponse = result.RawResponse;
            payment.ProviderTransactionId = result.ProviderTransactionId;
            payment.ProviderPaymentTransactionId = result.ProviderPaymentTransactionId;
            payment.ErrorMessage = payment.Provider == "NestPay" && !result.Success
                ? "İmzalı banka sonucu ödeme kaydıyla eşleşmedi veya tam 3D onayı yok. Tahsilat durumunu bankadan doğrulayın."
                : "Doğrulanmış tahsilat var; rezervasyon durumu veya bakiyesi değişmiş. Mutabakat gerekli.";
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                _context.ChangeTracker.Clear();
                payment = await _context.Payments.SingleAsync(p => p.Id == paymentId);
                if (payment.Status == "Success") return await CompletedResult(payment);
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            {
                _context.ChangeTracker.Clear();
            }
        }
        return (false, "Tahsilatın rezervasyonla eşleştirilmesi için otelle iletişime geçin.", payment.ReservationId, null);
    }

    // Group rooms are no longer passed in the redirect URL; the confirmation page derives them from the group.
    private Task<(bool Success, string? ErrorMessage, int ReservationId, string? ExtraIds)> CompletedResult(Payment payment) =>
        Task.FromResult<(bool Success, string? ErrorMessage, int ReservationId, string? ExtraIds)>((true, null, payment.ReservationId, null));

    public async Task<(bool Success, string? ErrorMessage, decimal RefundedTotal)> RefundAllForReservationAsync(
        int reservationId, string ipAddress, bool wholeGroup = false, string? actor = null)
    {
        var room = await _context.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.Id, r.ExternalId, r.PaidAmount })
            .SingleOrDefaultAsync();
        if (room == null) return (false, "Rezervasyon bulunamadı.", 0);
        var group = room.ExternalId?.StartsWith(ReservationGroupKey.Prefix, StringComparison.Ordinal) == true;
        if (wholeGroup && !group) return (false, "Bu kayıt grup rezervasyonu değil.", 0);
        var ids = group
            ? await _context.Reservations.AsNoTracking().Where(r => r.ExternalId == room.ExternalId)
                .Select(r => r.Id).ToListAsync()
            : [reservationId];
        var payments = await _context.Payments.AsNoTracking()
            .Where(p => ids.Contains(p.ReservationId) && p.Status == "Success" && p.Amount > p.RefundedAmount)
            .OrderBy(p => p.Id)
            .Select(p => new { p.Id, Remaining = p.Amount - p.RefundedAmount, p.ExchangeRateToTry })
            .ToListAsync();
        if (payments.Count == 0) return (false, "İade edilebilir kart ödemesi bulunamadı.", 0);

        var roomOnly = group && !wholeGroup;
        var onlineShareTry = roomOnly
            ? await _context.PaymentEntries.AsNoTracking()
                .Where(e => e.ReservationId == reservationId && e.PaymentId != null)
                .SumAsync(e => (decimal?)e.Amount) ?? 0m
            : 0m;
        var shareTry = roomOnly ? Math.Min(room.PaidAmount, Math.Max(0m, onlineShareTry)) : decimal.MaxValue;
        if (roomOnly && shareTry <= 0)
            return (false, "Bu odaya işlenmiş kart ödemesi yok; diğer odaların payı iade edilmedi.", 0);

        decimal refundedTry = 0;
        var errors = new List<string>();
        foreach (var payment in payments)
        {
            if (shareTry <= 0) break;
            var rate = payment.ExchangeRateToTry > 0 ? payment.ExchangeRateToTry : 1m;
            var ownPaymentShare = roomOnly ? await _context.PaymentEntries.AsNoTracking()
                .Where(e => e.PaymentId == payment.Id && e.ReservationId == reservationId).SumAsync(e => (decimal?)e.Amount) ?? 0 : 0;
            var amount = roomOnly ? Math.Min(payment.Remaining,
                RefundAllocation.InPaymentCurrency(Math.Min(shareTry, Math.Max(0, ownPaymentShare)), rate)) : payment.Remaining;
            if (amount <= 0) continue;
            var result = await RefundPaymentAsync(new PaymentRefundRequestDto
            {
                PaymentId = payment.Id, TargetReservationId = roomOnly ? reservationId : null,
                Amount = amount, Type = "Refund", Reason = "OTHER", Description = "Rezervasyon iptali",
                IpAddress = ipAddress, CreatedBy = actor
            });
            if (result.Success)
            {
                var applied = Math.Round(result.Amount * rate, 2);
                refundedTry += applied;
                if (roomOnly) shareTry -= applied;
            }
            else
            {
                errors.Add($"Ödeme #{payment.Id}: {result.ErrorMessage}");
                // Sonucu bilinmeyen iade yeniden gönderilmez ve sıradaki ödemeye geçilmez.
                if (result.OutcomeUnknown) break;
            }
        }
        if (errors.Count == 0 && refundedTry == 0) return (false, "Bu odaya ait iade edilebilir kart payı bulunamadı.", 0);
        return (errors.Count == 0, errors.Count == 0 ? null : string.Join(" | ", errors), refundedTry);
    }

}

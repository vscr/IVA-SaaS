using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Misafir oda detayı ve sihirbazı (15.11.2026). Hata: oda detayı koşulu "bugün + 30 gün" girişiyle kuruyordu; 18–20 Kasım
// seçen misafir Aralık tarihli ücretsiz iptal görüyordu. Kurallar:
//   • Tarih yokken GENEL kural, somut tarih yok.
//   • Tarih seçilince koşul ve toplam rezervasyon akışının AYNI hesabından (ReservationService.QuoteAsync); son ücretsiz
//     iptal günü girişten türetilir.
//   • Ek hizmet kartındaki "bu konaklama için" tutarı, fiyat dökümü ve kayıt aynı hesaptan (ExtraServicePrice.StayAmount).
public sealed class GuestStayQuoteTests
{
    // ===== (a) TARİH YOKKEN GENEL KURAL =====

    [Fact]
    public async Task Without_dates_the_general_rule_has_no_concrete_date()
    {
        await using var db = Db(Memory());
        var service = Policies(db, new() { [CancellationPolicySettings.DefaultFreeDaysKey] = "7", [CancellationPolicySettings.DefaultPrepaymentNightsKey] = "1" });

        var text = await service.BuildGeneralSummaryAsync();

        Assert.StartsWith("policy.name_default: Girişten 7 gün öncesine kadar ücretsiz iptal.", text);
        Assert.Contains("policy.prepayment", text);
        Assert.DoesNotContain("policy.free_until", text);          // tarihli satır ("... (18 Kasım 2026)") kullanılmaz
        Assert.DoesNotMatch(@"\d{1,2}\s+\p{L}+\s+\d{4}", text);
        Assert.DoesNotContain(DateTime.Today.Year.ToString(CultureInfo.InvariantCulture), text);
    }

    [Fact]
    public async Task Without_dates_a_future_season_says_terms_vary_but_an_ended_season_does_not()
    {
        await using var db = Db(Memory());
        db.CancellationPolicies.Add(new CancellationPolicy
        {
            Name = "Geçen yaz", StartDate = DateTime.Today.AddYears(-1), EndDate = DateTime.Today.AddDays(-1),
            FreeCancellationDays = 30, PrepaymentNights = 2, IsActive = true
        });
        await db.SaveChangesAsync();
        var service = Policies(db, new() { [CancellationPolicySettings.DefaultFreeDaysKey] = "0" });
        Assert.StartsWith("policy.name_default: policy.free_until_checkin", await service.BuildGeneralSummaryAsync());

        db.CancellationPolicies.Add(new CancellationPolicy
        {
            Name = "Yaz", StartDate = DateTime.Today.AddDays(40), EndDate = DateTime.Today.AddDays(90),
            FreeCancellationDays = 30, PrepaymentNights = 2, IsActive = true
        });
        await db.SaveChangesAsync();
        Assert.Equal("rooms.cancellation_varies", await service.BuildGeneralSummaryAsync());
    }

    // ===== (b) SEÇİLEN TARİHLER: KOŞUL GİRİŞTEN TÜRER (QuoteAsync) =====

    [Fact]
    public async Task Selected_dates_resolve_the_free_cancellation_date_from_check_in_including_a_season()
    {
        await using var db = Db(Memory());
        // Varsayılan dil Türkçe: sezon adı olduğu gibi gösterilir.
        db.Languages.Add(new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsActive = true, IsDefault = true, DisplayOrder = 1 });
        await db.SaveChangesAsync();
        var room = await RoomAsync(db);
        var policies = Policies(db, new() { [CancellationPolicySettings.DefaultFreeDaysKey] = "7" });
        var reservations = Website(db, policies);

        // Genel koşul: 18–20 gibi yakın bir konaklama, giriş − 7 gün (eski hata: bugün + 30 − 7).
        var near = DateTime.Today.AddDays(12);
        var quote = await reservations.QuoteAsync([Stay(room, near, near.AddDays(2))]);
        Assert.True(quote.Success, quote.Error);
        Assert.Equal(near.AddDays(-7), quote.Rooms[0].Policy!.FreeCancellationUntil);
        Assert.NotEqual(DateTime.Today.AddDays(30 - 7), quote.Rooms[0].Policy!.FreeCancellationUntil);

        // Sezon koşulu girişe göre seçilir: girişi sezonda olan konaklama sezonun gün sayısını alır.
        var seasonIn = DateTime.Today.AddDays(60);
        db.CancellationPolicies.Add(new CancellationPolicy
        {
            Name = "Bayram", StartDate = seasonIn.AddDays(-2), EndDate = seasonIn.AddDays(2),
            FreeCancellationDays = 21, PrepaymentNights = 1, IsActive = true
        });
        await db.SaveChangesAsync();
        var seasonal = await reservations.QuoteAsync([Stay(room, seasonIn, seasonIn.AddDays(3))]);
        Assert.True(seasonal.Success, seasonal.Error);
        Assert.Equal("Bayram", seasonal.Rooms[0].Policy!.PolicyName);
        Assert.Equal(seasonIn.AddDays(-21), seasonal.Rooms[0].Policy!.FreeCancellationUntil);
        Assert.StartsWith("Bayram: policy.free_until", seasonal.Rooms[0].PolicyText);
    }

    // ===== (c) EK HİZMET TUTARI: BİRİM TÜRÜNE GÖRE, KAYITLA AYNI =====

    [Theory]
    [InlineData(ExtraServicePricingType.PerPersonPerNight, 350, 2, 2, 1400)]
    [InlineData(ExtraServicePricingType.PerPersonPerNight, 350, 3, 1, 1050)]
    [InlineData(ExtraServicePricingType.FixedPerReservation, 500, 2, 4, 500)]
    [InlineData(ExtraServicePricingType.FixedPerReservation, 0, 2, 2, 0)]
    public void Extra_stay_amount_follows_the_unit_type(ExtraServicePricingType type, decimal unit, int adults, int nights, decimal expected) =>
        Assert.Equal(expected, ExtraServicePrice.StayAmount(type, unit, adults, nights));

    [Fact]
    public async Task Extra_stay_amount_equals_what_the_quote_and_the_booking_charge()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var perNight = new ExtraService { Name = "Kahvaltı", PricingType = ExtraServicePricingType.PerPersonPerNight, IsActive = true };
        var fixedFee = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
        db.ExtraServices.AddRange(perNight, fixedFee);
        await db.SaveChangesAsync();
        db.RoomExtraServices.AddRange(
            new RoomExtraService { RoomId = room, ExtraServiceId = perNight.Id, Price = 350 },
            new RoomExtraService { RoomId = room, ExtraServiceId = fixedFee.Id, Price = 500 });
        await db.SaveChangesAsync();
        var reservations = Website(db, Policies(db, []));
        var checkIn = DateTime.Today.AddDays(15);

        var plain = await reservations.QuoteAsync([Stay(room, checkIn, checkIn.AddDays(2))]);
        var withExtras = Stay(room, checkIn, checkIn.AddDays(2));
        withExtras.SelectedExtraServices = [new() { ExtraServiceId = perNight.Id }, new() { ExtraServiceId = fixedFee.Id }];
        var quoted = await reservations.QuoteAsync([withExtras]);
        Assert.True(quoted.Success, quoted.Error);

        var shown = new[] { ExtraServicePrice.StayAmount(ExtraServicePricingType.PerPersonPerNight, 350, 2, 2),
                            ExtraServicePrice.StayAmount(ExtraServicePricingType.FixedPerReservation, 500, 2, 2) };
        Assert.Equal(shown, quoted.Rooms[0].ExtraServices.Select(e => e.TotalAmount).ToArray());
        Assert.Equal(plain.Total + shown.Sum(), quoted.Total);

        withExtras.GuestName = "Stay Guest";
        withExtras.GuestPhone = "5551112233";
        var (code, error, ids) = await reservations.CreateBookingAsync([withExtras]);
        Assert.Equal(BookingQuoteCode.Ok, code);
        Assert.Null(error);
        Assert.Equal(quoted.Total, (await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == ids[0])).TotalPrice);
    }

    // ===== HTTP: ODA DETAYI = REZERVASYON AKIŞI =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomDetailShowsGeneralRuleThenTheSelectedStaysTermsAndTotalExactlyLikeTheBookingFlow()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "stay-quote");
        var other = await SeedAsync(host, "stay-quote-other");
        using var guest = host.Client(hotel.Host);
        var checkIn = DateTime.Today.AddDays(20);
        var checkOut = checkIn.AddDays(2);

        // (a) Tarih yok: genel kural, somut tarih yok.
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, $"/Room/Details/{hotel.Room}"));
        var note = Regex.Match(page, "id=\"roomPolicyNote\"[\\s\\S]*?</p>").Value;
        Assert.Contains("Girişten 7 gün öncesine kadar ücretsiz iptal.", note);
        Assert.DoesNotMatch(@"\d{1,2}\s+\p{L}+\s+\d{4}", note);
        Assert.Contains("stayQuoteUrl: \"/Room/StayQuote\"", page);

        // Sezon koşulu (5 gün) ve sezon fiyatı (gecelik 1500) seçilen konaklamayı kapsar.
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.CancellationPolicies.Add(new CancellationPolicy
            {
                Name = "Kasım Özel", StartDate = checkIn.AddDays(-3), EndDate = checkIn.AddDays(3),
                FreeCancellationDays = 5, PrepaymentNights = 1, IsActive = true
            });
            db.RoomPricings.Add(new RoomPricing { RoomId = hotel.Room, StartDate = checkIn.AddDays(-3), EndDate = checkIn.AddDays(5), Price = 1500, SeasonName = "Kasım" });
            await db.SaveChangesAsync();
        }
        // Sezon tanımlıyken tarihsiz sayfa kesin söz vermez.
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, $"/Room/Details/{hotel.Room}"));
        Assert.Contains("sezona göre değişir", Regex.Match(page, "id=\"roomPolicyNote\"[\\s\\S]*?</p>").Value);

        // (b) Tarih seçildi: son ücretsiz iptal günü girişten türer (giriş − 5), bugün + 30'dan değil.
        var stay = await JsonAsync(guest, $"/Room/StayQuote?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guests=2");
        Assert.True(stay.GetProperty("success").GetBoolean(), stay.ToString());
        Assert.Equal(Iso(checkIn.AddDays(-5)), stay.GetProperty("freeUntil").GetString());
        Assert.Equal(2, stay.GetProperty("nights").GetInt32());
        Assert.Equal(3000m, stay.GetProperty("total").GetDecimal());       // sezon fiyatı × 2 gece
        var policyText = stay.GetProperty("policyText").GetString()!;
        Assert.StartsWith("Kasım Özel:", policyText);
        Assert.Contains(checkIn.AddDays(-5).ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("tr-TR")), policyText);

        // (c) Rezervasyon akışıyla AYNI: sihirbazın fiyat dökümü (Quote) ve oda doğrulaması (CheckAvailability).
        var quote = await QuoteAsync(guest, hotel.Room, checkIn, checkOut, extras: []);
        Assert.True(quote.GetProperty("success").GetBoolean(), quote.ToString());
        Assert.Equal(quote.GetProperty("total").GetDecimal(), stay.GetProperty("total").GetDecimal());
        Assert.Equal(quote.GetProperty("rooms")[0].GetProperty("policyText").GetString(), policyText);
        var check = await JsonAsync(guest, $"/Reservation/CheckAvailability?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guestCount=2");
        Assert.Equal(check.GetProperty("totalPrice").GetDecimal(), stay.GetProperty("total").GetDecimal());
        Assert.Equal(check.GetProperty("cancellationPolicy").GetProperty("text").GetString(), policyText);
        Assert.Equal(check.GetProperty("cancellationPolicy").GetProperty("freeUntil").GetString(), stay.GetProperty("freeUntil").GetString());

        // Kişi sayısı verilmezse sihirbazın varsayılanı (2); geçersiz tarih ve başka otelin odası sonuç vermez.
        var noGuests = await JsonAsync(guest, $"/Room/StayQuote?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}");
        Assert.Equal(2, noGuests.GetProperty("guestCount").GetInt32());
        Assert.Equal(stay.GetProperty("total").GetDecimal(), noGuests.GetProperty("total").GetDecimal());
        Assert.False((await JsonAsync(guest, $"/Room/StayQuote?roomId={hotel.Room}&checkIn={Iso(checkOut)}&checkOut={Iso(checkIn)}")).GetProperty("success").GetBoolean());
        Assert.False((await JsonAsync(guest, $"/Room/StayQuote?roomId={other.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}")).GetProperty("success").GetBoolean());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceCardAmountsEqualTheQuoteLinesAndTheFinalTotal()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "stay-extras");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic extras", [ModuleKeys.ExtraServices]);
        int perNight, fixedFee;
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var a = new ExtraService { Name = "Kahvaltı", PricingType = ExtraServicePricingType.PerPersonPerNight, IsActive = true };
            var b = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
            db.ExtraServices.AddRange(a, b);
            await db.SaveChangesAsync();
            db.RoomExtraServices.AddRange(
                new RoomExtraService { RoomId = hotel.Room, ExtraServiceId = a.Id, Price = 350 },
                new RoomExtraService { RoomId = hotel.Room, ExtraServiceId = b.Id, Price = 500 });
            await db.SaveChangesAsync();
            (perNight, fixedFee) = (a.Id, b.Id);
        }
        using var guest = host.Client(hotel.Host);
        var checkIn = DateTime.Today.AddDays(25);
        var checkOut = checkIn.AddDays(2);

        // Kart (CheckAvailability) ve fiyat dökümü (Quote extraOptions) aynı tutarı söyler: 350 × 2 yetişkin × 2 gece, 500 sabit.
        var check = await JsonAsync(guest, $"/Reservation/CheckAvailability?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guestCount=2");
        var cards = check.GetProperty("extraServices").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetInt32(), e => e.GetProperty("stayAmount").GetDecimal());
        Assert.Equal(1400m, cards[perNight]);
        Assert.Equal(500m, cards[fixedFee]);

        var plain = await QuoteAsync(guest, hotel.Room, checkIn, checkOut, extras: []);
        var options = plain.GetProperty("rooms")[0].GetProperty("extraOptions").EnumerateArray()
            .ToDictionary(e => e.GetProperty("id").GetInt32(), e => e.GetProperty("stayAmount").GetDecimal());
        Assert.Equal(cards, options);

        // Seçilince toplam tam o tutar kadar artar; satır tutarları kartla aynı.
        var selected = await QuoteAsync(guest, hotel.Room, checkIn, checkOut, extras: [perNight, fixedFee]);
        Assert.True(selected.GetProperty("success").GetBoolean(), selected.ToString());
        Assert.Equal(plain.GetProperty("total").GetDecimal() + 1900m, selected.GetProperty("total").GetDecimal());
        var lines = selected.GetProperty("rooms")[0].GetProperty("extraServices").EnumerateArray()
            .ToDictionary(e => e.GetProperty("id").GetInt32(), e => e.GetProperty("total").GetDecimal());
        Assert.Equal(cards, lines);

        // Kayıt aynı toplamla yazılır (sihirbazın gönderdiği ExpectedTotal ile karşılaştırılan hesap).
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var (code, error, ids) = await scope.ServiceProvider.GetRequiredService<IReservationService>().CreateBookingAsync([new ReservationCreateDto
            {
                RoomId = hotel.Room, CheckInDate = checkIn, CheckOutDate = checkOut, GuestCount = 2, GuestName = "Extras Guest",
                GuestPhone = "5551112233", SelectedExtraServices = [new() { ExtraServiceId = perNight }, new() { ExtraServiceId = fixedFee }]
            }]);
            Assert.Equal(BookingQuoteCode.Ok, code);
            Assert.Null(error);
            var saved = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.AsNoTracking().SingleAsync(r => r.Id == ids[0]);
            Assert.Equal(selected.GetProperty("total").GetDecimal(), saved.TotalPrice);
        }
    }

    // ===== SİHİRBAZ ODA PENCERESİ: "BU ODAYI SEÇ" YANINDAKİ TUTAR = SEÇİMDEN SONRAKİ FİYAT DÖKÜMÜ =====
    // Pencere StayQuote'a sihirbazın bu odaya yazacağı çocuk sayısını, yaşlarını ve planı verir; çocuk ücreti ve plan
    // yüzdesi toplamı değiştirdiği için sonuç sihirbazın Quote'uyla (özetin toplamı) ve CheckAvailability koşuluyla aynı olmalı.

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task StayQuoteWithChildrenAndPlanEqualsTheWizardQuoteAndCheckAvailabilityTerms()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "stay-children");
        int planId, nonRefundableId;
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var sp = scope.ServiceProvider;
            // 0–2 ücretsiz, 3–11 gecelik 250 ₺; oda en fazla 2 çocuk alır.
            await sp.GetRequiredService<ISiteSettingService>().SetValueAsync(ChildPolicy.BandsKey, "2:free;11:fixed:250");
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var room = await db.Rooms.SingleAsync(r => r.Id == hotel.Room);
            room.MaxChildren = 2;
            var plan = new RatePlan { Name = "Erken rezervasyon", AdjustmentPercent = -10, IsActive = true };
            var nonRefundable = new RatePlan { Name = "İade edilmez", AdjustmentPercent = -7, NonRefundable = true, IsActive = true };
            db.RatePlans.AddRange(plan, nonRefundable);
            await db.SaveChangesAsync();
            planId = plan.Id;
            nonRefundableId = nonRefundable.Id;
        }
        using var guest = host.Client(hotel.Host);
        var checkIn = DateTime.Today.AddDays(30);
        var checkOut = checkIn.AddDays(2);
        var stayUrl = $"/Room/StayQuote?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guests=2";

        // Çocuksuz eski çağrı değişmedi: 1000 × 2 gece.
        var adultsOnly = await JsonAsync(guest, stayUrl);
        Assert.True(adultsOnly.GetProperty("success").GetBoolean(), adultsOnly.ToString());
        Assert.Equal(2000m, adultsOnly.GetProperty("total").GetDecimal());
        Assert.Equal(0, adultsOnly.GetProperty("childCount").GetInt32());

        // 2 yetişkin + 5 ve 1 yaşında iki çocuk: 250 × 2 gece (1 yaş ücretsiz) = 500 çocuk ücreti.
        var withChildren = await JsonAsync(guest, stayUrl + "&children=2&childAges=5,1");
        Assert.True(withChildren.GetProperty("success").GetBoolean(), withChildren.ToString());
        Assert.Equal(2, withChildren.GetProperty("childCount").GetInt32());
        Assert.Equal(500m, withChildren.GetProperty("childFee").GetDecimal());
        Assert.Equal(2500m, withChildren.GetProperty("total").GetDecimal());

        // Seçimden sonra özetin toplamı (Quote) ve koşulu (CheckAvailability, odanın çocuk yaşlarıyla) aynı.
        var quote = await WizardQuoteAsync(guest, hotel.Room, checkIn, checkOut, children: [5, 1], planId: null);
        Assert.True(quote.GetProperty("success").GetBoolean(), quote.ToString());
        Assert.Equal(quote.GetProperty("total").GetDecimal(), withChildren.GetProperty("total").GetDecimal());
        Assert.Equal(quote.GetProperty("rooms")[0].GetProperty("policyText").GetString(), withChildren.GetProperty("policyText").GetString());
        var check = await JsonAsync(guest, $"/Reservation/CheckAvailability?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guestCount=2&childCount=2&childAges=5&childAges=1");
        Assert.Equal(check.GetProperty("cancellationPolicy").GetProperty("text").GetString(), withChildren.GetProperty("policyText").GetString());

        // Fiyat planı: %10 indirim oda ve çocuk bedeline ayrı uygulanır; plan koşulu özetteki plan koşuluyla aynı.
        var planned = await JsonAsync(guest, stayUrl + $"&children=2&childAges=5,1&ratePlanId={planId}");
        Assert.True(planned.GetProperty("success").GetBoolean(), planned.ToString());
        Assert.Equal(2250m, planned.GetProperty("total").GetDecimal());
        var plannedQuote = await WizardQuoteAsync(guest, hotel.Room, checkIn, checkOut, children: [5, 1], planId: planId);
        Assert.True(plannedQuote.GetProperty("success").GetBoolean(), plannedQuote.ToString());
        Assert.Equal(plannedQuote.GetProperty("total").GetDecimal(), planned.GetProperty("total").GetDecimal());
        Assert.Equal(plannedQuote.GetProperty("policyText").GetString(), planned.GetProperty("policyText").GetString());

        // H1 (24.11.2026): kartta iade edilmez seçiliyken pencere planı StayQuote'a geçirir; tutar ve koşul seçilen planın
        // (Quote ile aynı): %7 indirimli toplam, iade edilmez koşul metni, ön ödeme konaklamanın tamamı.
        var nr = await JsonAsync(guest, stayUrl + $"&ratePlanId={nonRefundableId}");
        Assert.True(nr.GetProperty("success").GetBoolean(), nr.ToString());
        Assert.Equal(1860m, nr.GetProperty("total").GetDecimal());
        Assert.NotEqual(adultsOnly.GetProperty("total").GetDecimal(), nr.GetProperty("total").GetDecimal());
        var nrQuote = await WizardQuoteAsync(guest, hotel.Room, checkIn, checkOut, children: [], planId: nonRefundableId);
        Assert.True(nrQuote.GetProperty("success").GetBoolean(), nrQuote.ToString());
        Assert.Equal(nrQuote.GetProperty("total").GetDecimal(), nr.GetProperty("total").GetDecimal());
        Assert.Equal(nrQuote.GetProperty("policyText").GetString(), nr.GetProperty("policyText").GetString());
        Assert.NotEqual(adultsOnly.GetProperty("policyText").GetString(), nr.GetProperty("policyText").GetString());
        Assert.Matches("1[.,]860", nr.GetProperty("policyText").GetString());

        // Çok odalı seçimde koşul grubun yetişkiniyle seçilir; tutar değişmez (oda bu odanın kişisiyle fiyatlanır).
        var inGroup = await JsonAsync(guest, stayUrl + "&policyGuests=6");
        Assert.True(inGroup.GetProperty("success").GetBoolean(), inGroup.ToString());
        Assert.Equal(adultsOnly.GetProperty("total").GetDecimal(), inGroup.GetProperty("total").GetDecimal());

        // Yaşı verilmeyen çocuk, okunamayan yaş ve odanın sınırını aşan çocuk teklif vermez (kayıttaki kural).
        Assert.False((await JsonAsync(guest, stayUrl + "&children=1")).GetProperty("success").GetBoolean());
        Assert.False((await JsonAsync(guest, stayUrl + "&children=1&childAges=x")).GetProperty("success").GetBoolean());
        Assert.False((await JsonAsync(guest, stayUrl + "&children=3&childAges=4,5,6")).GetProperty("success").GetBoolean());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task WizardRoomDialogOffersSelectionWithStayDetailsAndAccessibleMarkup()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "stay-dialog");
        using var guest = host.Client(hotel.Host);

        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));
        var dialog = Regex.Match(page, "<dialog[^>]*id=\"rwRoomDialog\"[\\s\\S]*?</dialog>").Value;
        Assert.NotEmpty(dialog);
        var open = Regex.Match(dialog, "^<dialog[^>]*>").Value;
        Assert.Contains("role=\"dialog\"", open);
        Assert.Contains("aria-modal=\"true\"", open);
        Assert.Contains("aria-labelledby=\"rwRoomDialogTitle\"", open);
        Assert.Contains("id=\"rwRoomDialogTitle\"", dialog);
        Assert.Contains("data-close-dialog", dialog);

        // "Bu odayı seç" listedeki düğmeyle aynı durum dilini kullanır (aria-pressed, "Seçildi"), çıkarma ayrıca sunulur.
        var select = Regex.Match(dialog, "<button[^>]*data-modal-select[\\s\\S]*?</button>").Value;
        Assert.Contains("id=\"rwRoomDialogSelect\"", select);
        Assert.Contains("aria-pressed=\"false\"", select);
        Assert.Contains("Bu odayı seç", select);
        Assert.Contains("Seçildi", select);
        Assert.Matches("<button[^>]*data-modal-remove[^>]*hidden[^>]*>Odayı çıkar</button>", dialog);

        // Düğmenin yanında konaklama: tarih/gece, bu odanın toplamı, iptal koşulu ve uyarı alanı.
        foreach (var part in new[] { "data-rd-dates", "data-rd-total", "data-rd-total-note", "data-rd-policy", "data-rd-note" })
            Assert.Contains(part, dialog);
        Assert.Contains("aria-label=\"Seçilen konaklama\"", dialog);

        // Tutar ve koşul sunucudan: oda penceresi StayQuote adresini ve galeri metinlerini yapılandırmadan alır.
        Assert.Contains("\"stayQuote\":\"/Room/StayQuote\"", page);
        foreach (var key in new[] { "galleryPrev", "galleryNext", "photoPosition", "cancellationTitle", "roomAdded", "roomRemoved" })
            Assert.Matches($"\"{key}\":\"[^\"]+\"", page);
    }

    // ===== YARDIMCILAR =====

    // Sihirbazın gönderdiği gibi: oda seçimi, kişi dağılımı (RoomSelections), çocuk yaşları ve plan.
    private static async Task<JsonElement> WizardQuoteAsync(HttpClient client, int roomId, DateTime checkIn, DateTime checkOut, int[] children, int? planId)
    {
        var page = await IsolatedSaasHost.PageAsync(client, "/Reservation/Create");
        var room = roomId.ToString(CultureInfo.InvariantCulture);
        var form = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", IsolatedSaasHost.Input(page, "__RequestVerificationToken")),
            new("CheckInDate", Iso(checkIn)), new("CheckOutDate", Iso(checkOut)),
            new("RoomId", room), new("GuestCount", "2"), new("ChildCount", children.Length.ToString(CultureInfo.InvariantCulture)),
            new("RatePlanId", planId?.ToString(CultureInfo.InvariantCulture) ?? ""),
            new("RoomSelections[0].RoomId", room), new("RoomSelections[0].GuestCount", "2"),
            new("RoomSelections[0].ChildCount", children.Length.ToString(CultureInfo.InvariantCulture)),
            new("RoomSelections[0].RatePlanId", planId?.ToString(CultureInfo.InvariantCulture) ?? "")
        };
        form.AddRange(children.Select(a => new KeyValuePair<string, string>("ChildAges", a.ToString(CultureInfo.InvariantCulture))));
        using var response = await client.PostAsync("/Reservation/Quote", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static ReservationCreateDto Stay(int room, DateTime checkIn, DateTime checkOut) => new()
    {
        RoomId = room, CheckInDate = checkIn, CheckOutDate = checkOut, GuestCount = 2, Source = ReservationSources.Direct
    };

    private static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options;

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options) => new(options, SingleTenantCompatibility.CreateContext());

    private static async Task<int> RoomAsync(ApplicationDbContext db)
    {
        var room = new Room { Name = "Bungalov", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    private static CancellationPolicyService Policies(ApplicationDbContext db, Dictionary<string, string?> settings)
    {
        var rooms = new RoomRepository(db);
        return new CancellationPolicyService(db, new FakeSettings(settings),
            new RoomPricingService(new RoomPricingRepository(db), rooms), new KeyTranslator());
    }

    private static ReservationService Website(ApplicationDbContext db, ICancellationPolicyService policies)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db, policies);
    }

    private sealed record StayHotel(Guid Id, string Host, int Room);

    private static async Task<StayHotel> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        var settings = sp.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync("setup_completed", "true");
        await settings.SetValueAsync(CancellationPolicySettings.DefaultFreeDaysKey, "7");
        await settings.SetValueAsync(CancellationPolicySettings.DefaultPrepaymentNightsKey, "1");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { RoomCode = "B1", Name = "Bungalov 1", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return new StayHotel(result.Tenant.Id, domain.Host, room.Id);
    }

    private static async Task<AsyncServiceScope> ScopeAsync(IsolatedSaasHost host, Guid tenant)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        return scope;
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<JsonElement> QuoteAsync(HttpClient client, int roomId, DateTime checkIn, DateTime checkOut, int[] extras)
    {
        var page = await IsolatedSaasHost.PageAsync(client, "/Reservation/Create");
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = IsolatedSaasHost.Input(page, "__RequestVerificationToken"),
            ["CheckInDate"] = Iso(checkIn), ["CheckOutDate"] = Iso(checkOut),
            ["RoomId"] = roomId.ToString(CultureInfo.InvariantCulture), ["GuestCount"] = "2", ["ChildCount"] = "0"
        };
        for (var i = 0; i < extras.Length; i++)
        {
            form[$"SelectedExtraServices[{i}].ExtraServiceId"] = extras[i].ToString(CultureInfo.InvariantCulture);
            form[$"SelectedExtraServices[{i}].RoomId"] = roomId.ToString(CultureInfo.InvariantCulture);
        }
        using var response = await client.PostAsync("/Reservation/Quote", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private sealed class FakeSettings(Dictionary<string, string?> values) : ISiteSettingService
    {
        public Task<string?> GetValueAsync(string key) => Task.FromResult(values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(values));
        public Task SetValueAsync(string key, string? value)
        {
            values[key] = value;
            return Task.CompletedTask;
        }
    }

    // Çeviri anahtarını olduğu gibi döner: metinde hangi parçaların basıldığı anahtardan okunur.
    private sealed class KeyTranslator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "tr";
        public string FlagIcon => "";
        public string Url(string path) => path;
    }
}

using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Panelde rezervasyonun "Fiyat planı" satırı (15.11.2026): detay sayfasında konaklama satırlarının yanında, listenin
// açılır detayında "Rezervasyon" kartında; her zaman görünür ve tek satırdır (eski ayrı "Fiyat planı"/"Pansiyon" satırları
// kalktı). Metin ReservationPlanText'ten: dondurulmuş plan adı ya da "Standart"; plan/pansiyon dondurulmamış kanal ve
// acente kaydında "Kanal fiyatı" / "Acente fiyatı"; bilinmeyen pansiyon uydurulmaz.
public sealed class ReservationPlanRowTests
{
    private static readonly ReservationPriceOrigin Own = ReservationPriceOrigin.Own;

    [Theory]
    [InlineData(null, BoardType.BedAndBreakfast, false, "Standart · Oda + Kahvaltı")]
    [InlineData("  ", BoardType.RoomOnly, false, "Standart · Sadece Oda")]
    [InlineData("Esnek %10 indirimli", BoardType.HalfBoard, false, "Esnek %10 indirimli · Yarım Pansiyon")]
    [InlineData("İade edilmez", BoardType.RoomOnly, false, "İade edilmez · Sadece Oda")]
    [InlineData("Yarım Pansiyon", BoardType.HalfBoard, false, "Yarım Pansiyon")]       // ad pansiyonla aynı: bir kez
    [InlineData(null, null, true, "Standart · Kahvaltı dahil")]                         // eski kayıt, kahvaltı işaretli
    [InlineData(null, null, false, "Standart")]                                        // eski kayıt, pansiyon bilinmiyor
    public void Own_reservation_line_shows_the_plan_or_standard_with_the_board(string? plan, BoardType? board, bool breakfast, string expected) =>
        Assert.Equal(expected, ReservationPlanText.Line(plan, board, breakfast, Own));

    [Fact]
    public void Channel_and_agency_lines_say_where_the_price_came_from()
    {
        Assert.Equal("Kanal fiyatı", ReservationPlanText.Line(null, null, false, ReservationPriceOrigin.Channel));
        // Channex eşlemesiyle satılan IVA planı dondurulmuşsa adı ve pansiyonu yazılır.
        Assert.Equal("Esnek · Oda + Kahvaltı", ReservationPlanText.Line("Esnek", BoardType.BedAndBreakfast, false, ReservationPriceOrigin.Channel));
        // Acente portalı kahvaltıyı açıkça sorar: işaretsiz = Sadece Oda.
        Assert.Equal("Acente fiyatı · Sadece Oda", ReservationPlanText.Line(null, null, false, ReservationPriceOrigin.Agency));
        Assert.Equal("Acente fiyatı · Oda + Kahvaltı", ReservationPlanText.Line(null, null, true, ReservationPriceOrigin.Agency));
        Assert.Equal("Kahvaltı ve akşam yemeği", ReservationPlanText.BoardDescription(BoardType.HalfBoard));
        Assert.Null(ReservationPlanText.BoardDescription(null));
    }

    [Theory]
    [InlineData(ReservationSources.Direct, null, null, null, ReservationPriceOrigin.Own)]
    [InlineData(ReservationSources.Direct, null, "GRP-AB12", null, ReservationPriceOrigin.Own)]
    [InlineData(ReservationSources.Referral, null, null, null, ReservationPriceOrigin.Own)]
    [InlineData(ReservationSources.Agency, null, null, null, ReservationPriceOrigin.Agency)]
    [InlineData(ReservationSources.Direct, 5, null, null, ReservationPriceOrigin.Agency)]
    [InlineData(ReservationSources.Booking, null, null, null, ReservationPriceOrigin.Channel)]
    [InlineData(ReservationSources.Other, null, "channex:p:b:0", null, ReservationPriceOrigin.Channel)]
    [InlineData(ReservationSources.Other, null, null, null, ReservationPriceOrigin.Own)]
    [InlineData(ReservationSources.Airbnb, null, "uid@airbnb", "ical:airbnb", ReservationPriceOrigin.Channel)]
    public void Origin_comes_from_agency_import_or_ota_source(string source, int? agencyId, string? externalId, string? importOwner, ReservationPriceOrigin expected) =>
        Assert.Equal(expected, ReservationPlanText.OriginOf(source, agencyId, externalId, importOwner));

    [Fact]
    public void Panel_reservation_with_an_ota_source_still_says_standard_when_its_board_is_frozen() =>
        Assert.Equal("Standart · Sadece Oda", ReservationPlanText.Line(null, BoardType.RoomOnly, false,
            ReservationPlanText.OriginOf(ReservationSources.Booking, null, null, null)));

    // ===== HTTP: detay sayfası ve listenin açılır detayı =====

    private sealed record Case(string Name, string Expected, bool NonRefundable, string? Description, Action<Reservation> Set);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Detail_and_list_panel_show_one_rate_plan_row_for_every_kind_of_reservation()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        const string slug = "plan-row-a";
        var email = slug + "@example.test";
        Guid tenantId;
        string tenantHost;
        var ids = new Dictionary<string, int>();
        var cases = new Case[]
        {
            new("standard-bb", "Standart · Oda + Kahvaltı", false, "Kahvaltı dahil", r => r.BoardType = BoardType.BedAndBreakfast),
            new("named-half", "Esnek %10 indirimli · Yarım Pansiyon", false, "Kahvaltı ve akşam yemeği", r =>
            { r.RatePlanName = "Esnek %10 indirimli"; r.BoardType = BoardType.HalfBoard; }),
            new("nonrefundable", "İade edilmez · Sadece Oda", true, "Öğün dahil değil", r =>
            { r.RatePlanName = "İade edilmez"; r.NonRefundable = true; r.BoardType = BoardType.RoomOnly; r.CancellationPolicyName = "İade edilmez"; }),
            new("legacy-breakfast", "Standart · Kahvaltı dahil", false, null, r => r.BreakfastIncluded = true),
            new("legacy-plain", "Standart", false, null, _ => { }),
            new("channel", "Kanal fiyatı", false, null, r =>
            { r.Source = ReservationSources.Booking; r.ExternalId = "channex:prop:book-1:0"; r.Notes = "Channex | BookingCom | OTA No: 1"; }),
            new("agency", "Acente fiyatı · Sadece Oda", false, null, r => r.Source = ReservationSources.Agency),
        };

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
                email, IsolatedSaasHost.Password, "Synthetic Owner");
            var catalog = sp.GetRequiredService<TenantCatalogService>();
            var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
            await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
            await catalog.SetActiveAsync(result.Tenant.Id, true);
            await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
            await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
            tenantId = result.Tenant.Id;
            tenantHost = domain.Host;
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var room = new Room { RoomCode = "101", Name = "Plan Room", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            var day = DateTime.Today.AddDays(20);
            var made = new List<(string Name, Reservation Row)>();
            foreach (var (c, i) in cases.Select((c, i) => (c, i)))
            {
                var reservation = new Reservation
                {
                    RoomId = room.Id, CheckInDate = day.AddDays(i * 3), CheckOutDate = day.AddDays(i * 3 + 2),
                    GuestName = "Plan Guest " + c.Name, GuestPhone = "555000000" + i, GuestCount = 2,
                    Source = ReservationSources.Direct, PaymentMethod = PaymentMethods.Cash, Status = ReservationStatus.Confirmed,
                    TotalPrice = 2000, Currency = "TL"
                };
                c.Set(reservation);
                db.Reservations.Add(reservation);
                made.Add((c.Name, reservation));
            }
            await db.SaveChangesAsync();
            foreach (var (name, row) in made) ids[name] = row.Id;
        }
        Assert.NotEqual(Guid.Empty, tenantId);

        using var owner = host.Client(tenantHost);
        await IsolatedSaasHost.LoginAsync(owner, email);

        foreach (var c in cases)
        {
            var detail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{ids[c.Name]}"));
            Assert.Equal(1, Regex.Matches(detail, "id=\"ratePlanRow\"").Count);
            Assert.Equal(1, Regex.Matches(detail, ">Fiyat planı<").Count);
            Assert.DoesNotContain("id=\"boardRow\"", detail);
            Assert.DoesNotContain(">Pansiyon<", detail);
            var row = Regex.Match(detail, "id=\"ratePlanRow\">(.*?)</div>", RegexOptions.Singleline).Groups[1].Value;
            Assert.Contains($"<span data-rate-plan-line>{c.Expected}</span>", row);
            Assert.Equal(c.NonRefundable, row.Contains("rate-plan-nonrefundable"));
            if (c.Description != null) Assert.Contains(c.Description, row);
            else Assert.DoesNotContain("text-muted", row);
            // Satır "Rezervasyon Detayları" kartının üstünde, konaklama satırlarının yanında: iptal koşulundan önce.
            Assert.True(detail.IndexOf("id=\"ratePlanRow\"", StringComparison.Ordinal) < detail.IndexOf("id=\"termsConsentRow\"", StringComparison.Ordinal));
        }

        // Liste: her kaydın açılır detayında "Rezervasyon" kartı aynı metni gösterir (masaüstü ve mobil aynı içerik).
        var list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ReservationManagement?SearchTerm=Plan%20Guest"));
        var bookingCards = Regex.Matches(list, "<section class=\"rd-card rd-card-booking\">(.*?)</section>", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).ToList();
        foreach (var c in cases)
        {
            var cards = bookingCards.Where(card => card.Contains($"#{ids[c.Name]}<", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(cards);
            foreach (var card in cards)
            {
                Assert.Equal(1, Regex.Matches(card, ">Fiyat planı<").Count);
                Assert.Contains($">{c.Expected}</span>", card);
                Assert.Equal(c.NonRefundable, card.Contains("rate-plan-nonrefundable"));
            }
        }
    }
}

using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Fiyat Planları sadeleştirmesi (14.11.2026, panel #6): planın sonucu tek cümle, örnek toplam, kayıt bildirimi ve alan
// hatası. Cümle yalnız gösterimdir; örnek tutar sitede/kayıtta kullanılan RatePlanPricing.Apply ile bulunur.
// Sayfa betiği aynı sözcükleri kullanır; davranış testi Node ile ayrıca çalıştırılır:
//     node --test IVA.HotelManagement.Tests/js/admin-rate-plan.test.js
// Not: planda sabit tutar alanı yoktur (yalnız yüzde); "sabit tutar" cümlesi bu yüzden yoktur.
public sealed class RatePlanSummaryTests
{
    [Theory]
    [InlineData(20, "Standart fiyatın %20 fazlası")]
    [InlineData(12.5, "Standart fiyatın %12,5 fazlası")]
    [InlineData(-10, "Standart fiyattan %10 ucuz")]
    [InlineData(-7.25, "Standart fiyattan %7,25 ucuz")]
    [InlineData(0, "Standart fiyatla aynı")]
    public void Price_part_says_up_down_or_same(decimal percent, string expected) =>
        Assert.Equal(expected, RatePlanSummary.PriceText(percent));

    [Fact]
    public void Refund_part_follows_the_non_refundable_switch()
    {
        Assert.Equal("İade edilmez", RatePlanSummary.RefundText(true));
        Assert.Equal("İptal koşulu sezona göre", RatePlanSummary.RefundText(false));
    }

    [Theory]
    [InlineData(BoardType.RoomOnly, null, "Kahvaltı yok")]
    [InlineData(BoardType.BedAndBreakfast, false, "Kahvaltı dahil")]
    [InlineData(BoardType.HalfBoard, null, "Kahvaltı ve akşam yemeği dahil")]
    [InlineData(BoardType.FullBoard, true, "Üç öğün dahil")]
    [InlineData(BoardType.AllInclusive, false, "Her şey dahil")]
    [InlineData(null, true, "Kahvaltı dahil")]       // Standart'la aynı, odalar kahvaltılı
    [InlineData(null, false, "Kahvaltı yok")]        // Standart'la aynı, odalar kahvaltısız
    [InlineData(null, null, "Öğün odaya göre")]      // odalar karışık
    public void Meal_part_uses_the_plan_board_or_the_rooms_standard(BoardType? board, bool? standardBreakfast, string expected) =>
        Assert.Equal(expected, RatePlanSummary.MealText(board, standardBreakfast));

    [Fact]
    public void Headline_is_one_plain_sentence()
    {
        Assert.Equal("Standart fiyatın %20 fazlası · İade edilmez · Kahvaltı dahil",
            RatePlanSummary.Headline(20, true, BoardType.BedAndBreakfast, false));
        Assert.Equal("Standart fiyattan %10 ucuz · İptal koşulu sezona göre · Kahvaltı yok",
            RatePlanSummary.Headline(-10, false, null, false));
        Assert.Equal("Standart fiyatla aynı · İptal koşulu sezona göre · Kahvaltı ve akşam yemeği dahil",
            RatePlanSummary.Headline(0, false, BoardType.HalfBoard, true));
    }

    [Fact]
    public void Example_total_uses_the_same_pricing_as_the_site()
    {
        Assert.Equal("3 gece B1: 7.500 ₺ → 9.000 ₺", RatePlanSummary.Example("B1", 2500, 3, 20));
        Assert.Equal("3 gece B1: 7.500 ₺ → 6.750 ₺", RatePlanSummary.Example(" B1 ", 2500, 3, -10));
        // Yuvarlama sitedeki gibi tam liraya: 999 × 3 × 0,9 = 2697,3 → 2.697.
        Assert.Equal("3 gece Oda: 2.997 ₺ → " + MoneyFormat.N0(RatePlanPricing.Apply(2997, -10)) + " ₺", RatePlanSummary.Example("Oda", 999, 3, -10));
        Assert.Null(RatePlanSummary.Example("B1", 0, 3, 20));      // fiyat yok
        Assert.Null(RatePlanSummary.Example("B1", 2500, 3, 0));    // plan fiyatı değiştirmiyor
        Assert.Null(RatePlanSummary.Example("", 2500, 3, 20));
    }

    [Fact]
    public void Saved_message_names_the_plan_and_the_site_change()
    {
        Assert.Equal("\"Erken rezervasyon\" seçeneği kaydedildi.", RatePlanSummary.SavedMessage(" Erken rezervasyon ", false, false));
        Assert.Equal("\"Erken rezervasyon\" seçeneği kaydedildi.", RatePlanSummary.SavedMessage("Erken rezervasyon", true, true));
        Assert.Equal("\"Erken rezervasyon\" seçeneği kaydedildi. Rezervasyon sitelerinde satışa açılacak.",
            RatePlanSummary.SavedMessage("Erken rezervasyon", false, true));
        Assert.Equal("\"Erken rezervasyon\" seçeneği kaydedildi. Rezervasyon sitelerinde satışa kapatılacak.",
            RatePlanSummary.SavedMessage("Erken rezervasyon", true, false));
        Assert.Equal("\"Hafta sonu\" seçeneği eklendi.", RatePlanSummary.SavedMessage("Hafta sonu", null, false));
        Assert.Equal("\"Hafta sonu\" seçeneği eklendi. Rezervasyon sitelerinde satışa açılacak.", RatePlanSummary.SavedMessage("Hafta sonu", null, true));
        // Sitelerde satış = işaret açık VE plan aktif.
        Assert.True(RatePlanSummary.OnSites(true, true));
        Assert.False(RatePlanSummary.OnSites(true, false));
        Assert.False(RatePlanSummary.OnSites(false, true));
    }

    [Fact]
    public void Validation_points_at_the_field_and_keeps_the_service_messages()
    {
        RatePlanValidation.Error? Check(Action<RatePlanDto> change)
        {
            var dto = new RatePlanDto { Name = "Plan", AdjustmentPercent = -10, IsActive = true };
            change(dto);
            return RatePlanValidation.Check(dto);
        }
        Assert.Null(Check(_ => { }));
        Assert.Equal(new RatePlanValidation.Error(RatePlanValidation.Name, "Seçeneğe bir ad verin."), Check(d => d.Name = " "));
        Assert.Equal(RatePlanValidation.Name, Check(d => d.Name = new string('a', 101))!.Field);
        Assert.Equal(RatePlanValidation.Percent, Check(d => d.AdjustmentPercent = 101)!.Field);
        Assert.Equal(RatePlanValidation.Percent, Check(d => d.AdjustmentPercent = -91)!.Field);
        Assert.Equal(RatePlanValidation.Board, Check(d => d.BoardType = (BoardType)99)!.Field);
        Assert.Equal(RatePlanValidation.Note, Check(d => d.IncludesNote = new string('a', 201))!.Field);
        Assert.Equal(RatePlanValidation.Translations,
            Check(d => d.Translations = [new() { LangCode = "en", IncludesNote = new string('a', 201) }])!.Field);
        var same = Check(d => d.AdjustmentPercent = 0)!;
        Assert.Equal(RatePlanValidation.Percent, same.Field);
        Assert.StartsWith("Seçenek Standart'tan farklı olmalı", same.Message);
        // %0 ama iade edilmez ya da pansiyon tipi seçili: geçerli.
        Assert.Null(Check(d => { d.AdjustmentPercent = 0; d.NonRefundable = true; }));
        Assert.Null(Check(d => { d.AdjustmentPercent = 0; d.BoardType = BoardType.BedAndBreakfast; }));
    }

    // Sayfa betiği sunucuyla aynı sözcükleri yazar; sayfa betiği yükler ve eski teknik sözcükleri kullanmaz.
    [Fact]
    public void Page_script_and_view_use_the_same_plain_words()
    {
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        var script = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "pages", "admin-rate-plan.js"));
        Assert.Contains($"'{RatePlanSummary.RefundText(true)}'", script);
        Assert.Contains($"'{RatePlanSummary.RefundText(false)}'", script);
        Assert.Contains($"'{RatePlanSummary.PriceText(0)}'", script);
        Assert.Contains("`Standart fiyatın ${percent(pct)} fazlası`", script);
        Assert.Contains("`Standart fiyattan ${percent(pct)} ucuz`", script);

        // 23.11.2026: seçenekler Fiyatlar sayfasında (Prices/Index + _Options + _OptionFields).
        var view = File.ReadAllText(Path.Combine(web, "Views", "Admin", "Prices", "Index.cshtml"))
            + File.ReadAllText(Path.Combine(web, "Views", "Admin", "Prices", "_Options.cshtml"));
        var fields = File.ReadAllText(Path.Combine(web, "Views", "Admin", "Prices", "_OptionFields.cshtml"));
        Assert.Contains("<script src=\"~/js/pages/admin-rate-plan.js\" asp-append-version=\"true\"></script>", view);
        foreach (var jargon in new[] { "OTA", "Plan Farkı", "Plan farkı", "varsayım" })
        {
            Assert.DoesNotContain(jargon, view);
            Assert.DoesNotContain(jargon, fields);
        }
    }
}

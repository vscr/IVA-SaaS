using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage TranslationCoverageTests (T3e, birebir + tenant bağlamı): "Bu dil yayına hazır mı?" göstergesi.
// ⚠️ Korunan kurallar:
//   • Varsayılan dil (TR) her zaman %100 — içerik zaten o dilde giriliyor.
//   • "Çevrilmiş" ölçütü her kalemde aynı: yalnızca başlık girilmiş kayıt tam sayılmaz.
public sealed class TranslationCoverageTests
{
    private static ApplicationDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("coverage-" + Guid.NewGuid()).Options, IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext());

    private static async Task<(Language Tr, Language En)> SeedLanguagesAsync(ApplicationDbContext ctx)
    {
        var tr = new Language { Code = "tr", Name = "Türkçe", IsActive = true, IsDefault = true, DisplayOrder = 1 };
        var en = new Language { Code = "en", Name = "İngilizce", IsActive = true, DisplayOrder = 2 };
        ctx.Languages.AddRange(tr, en);
        await ctx.SaveChangesAsync();
        return (tr, en);
    }

    private static TranslationCoverageService NewService(
        ApplicationDbContext ctx, Dictionary<string, string?>? settings = null) =>
        new(ctx, new FakeSettings(settings ?? []));

    // ===== SAF HESAP =====

    [Theory]
    [InlineData(0, 10, 0)]
    [InlineData(5, 10, 50)]
    [InlineData(10, 10, 100)]
    [InlineData(1, 3, 33)]
    public void Yuzde_Hesabi(int done, int total, int expected)
    {
        Assert.Equal(expected, new CoverageItem("x", done, total).Percent);
    }

    [Fact]
    public void Toplam_Sifirsa_Tam_Sayilir()
    {
        // Hiç oda yoksa "oda çevirisi %0" demek yanıltıcı olurdu.
        var item = new CoverageItem("Oda metinleri", 0, 0);

        Assert.Equal(100, item.Percent);
        Assert.True(item.IsComplete);
        Assert.Equal(0, item.Missing);
    }

    [Fact]
    public void Varsayilan_Dil_Her_Zaman_Tam()
    {
        var coverage = TranslationCoverage.ForDefaultLanguage("tr", "Türkçe",
        [
            new CoverageItem("Arayüz metinleri", 0, 120),
            new CoverageItem("Oda metinleri", 0, 14)
        ]);

        Assert.True(coverage.IsDefault);
        Assert.Equal(100, coverage.Percent);
        Assert.True(coverage.IsComplete);
        Assert.All(coverage.Items, i => Assert.True(i.IsComplete));
    }

    [Theory]
    [InlineData(100, "full")]
    [InlineData(80, "partial")]
    [InlineData(50, "partial")]
    [InlineData(49, "low")]
    [InlineData(0, "low")]
    public void Seviye_Yuzdeye_Gore(int percent, string expected)
    {
        var coverage = new LanguageCoverage("en", "İngilizce", false,
            [new CoverageItem("x", percent, 100)]);

        Assert.Equal(expected, coverage.Level);
    }

    // ===== SERVİS =====

    [Fact]
    public async Task Varsayilan_Dil_Servis_Tarafinda_Da_Tam()
    {
        await using var ctx = NewContext();
        var (tr, _) = await SeedLanguagesAsync(ctx);

        ctx.Rooms.Add(new Room { RoomCode = "ELW-01", Name = "Amlakit", IsActive = true, Capacity = 2 });
        ctx.Translations.Add(new Translation { LanguageId = tr.Id, Key = "nav.home", Value = "Ana Sayfa", Section = "nav" });
        await ctx.SaveChangesAsync();

        var coverage = await NewService(ctx).GetCoverageAsync();
        var turkish = coverage.Single(c => c.LanguageCode == "tr");

        Assert.Equal(100, turkish.Percent);
    }

    [Fact]
    public async Task Yalnizca_Adi_Girilmis_Oda_Cevrilmis_Sayilmaz()
    {
        await using var ctx = NewContext();
        var (_, en) = await SeedLanguagesAsync(ctx);

        var room = new Room { RoomCode = "ELW-01", Name = "Amlakit", IsActive = true, Capacity = 2 };
        ctx.Rooms.Add(room);
        await ctx.SaveChangesAsync();

        ctx.RoomTranslations.Add(new RoomTranslation
        {
            RoomId = room.Id,
            LanguageId = en.Id,
            Name = "Amlakit Room",
            Description = null            // açıklama yok → eksik
        });
        await ctx.SaveChangesAsync();

        var english = (await NewService(ctx).GetCoverageAsync()).Single(c => c.LanguageCode == "en");
        var rooms = english.Items.Single(i => i.Label == "Oda metinleri");

        Assert.Equal(0, rooms.Done);
        Assert.Equal(1, rooms.Total);

        // Açıklama da girilince tam sayılır
        var translation = await ctx.RoomTranslations.SingleAsync();
        translation.Description = "A room with a valley view.";
        await ctx.SaveChangesAsync();

        var after = (await NewService(ctx).GetCoverageAsync()).Single(c => c.LanguageCode == "en");
        Assert.True(after.Items.Single(i => i.Label == "Oda metinleri").IsComplete);
    }

    [Fact]
    public async Task Pasif_Oda_Sayilmaz()
    {
        await using var ctx = NewContext();
        await SeedLanguagesAsync(ctx);

        ctx.Rooms.AddRange(
            new Room { RoomCode = "ELW-01", Name = "Aktif", IsActive = true, Capacity = 2 },
            new Room { RoomCode = "ELW-02", Name = "Pasif", IsActive = false, Capacity = 2 });
        await ctx.SaveChangesAsync();

        var english = (await NewService(ctx).GetCoverageAsync()).Single(c => c.LanguageCode == "en");

        Assert.Equal(1, english.Items.Single(i => i.Label == "Oda metinleri").Total);
    }

    // SaaS farkı: yasal belgeler CMS sayfasıdır (Page.LegalDocument). Yalnız yayındaki yasal sayfa sayılır, belge başına bir
    // sayfa; dilde çeviri metni varsa ya da Türkçe metin boşken dilin taslağı (LegalDrafts: EN/AR) gösteriliyorsa dolu.
    [Fact]
    public async Task Yasal_Metinler_Yayindaki_Yasal_Sayfalardan_Sayilir()
    {
        await using var ctx = NewContext();
        var (_, en) = await SeedLanguagesAsync(ctx);

        Page Legal(string document, string slug, string? content, bool published = true) =>
            new() { Slug = slug, Title = slug, Content = content, LegalDocument = document, IsPublished = published };
        var privacy = Legal(LegalDrafts.Privacy, "gizlilik", "Türkçe metin");
        var distance = Legal(LegalDrafts.DistanceSales, "mesafeli-satis", "Türkçe özel metin");
        ctx.Pages.AddRange(
            privacy,
            distance,
            Legal(LegalDrafts.CancellationRefund, "iptal-iade", null),               // metin boş → EN taslağı
            Legal(LegalDrafts.Privacy, "gizlilik-2", null),                          // aynı belgenin ikinci sayfası sayılmaz
            Legal(LegalDrafts.DistanceSales, "taslak-satis", null, published: false), // yayında değil
            new Page { Slug = "hakkimizda", Title = "Hakkımızda", Content = "Metin", IsPublished = true });
        await ctx.SaveChangesAsync();
        ctx.PageTranslations.AddRange(
            new PageTranslation { PageId = privacy.Id, LanguageId = en.Id, Title = "Privacy", Content = "English text" },
            new PageTranslation { PageId = distance.Id, LanguageId = en.Id, Title = "Distance sales", Content = "   " });
        await ctx.SaveChangesAsync();

        var english = (await NewService(ctx).GetCoverageAsync()).Single(c => c.LanguageCode == "en");
        var legal = english.Items.Single(i => i.Label == "Yasal metinler");

        Assert.Equal(2, legal.Done);   // gizlilik (çeviri) + iptal-iade (taslak); mesafeli satış Türkçe görünür
        Assert.Equal(3, legal.Total);
        // Yasal sayfalar içerik sayfalarında ikinci kez sayılmaz.
        Assert.Equal(1, english.Items.Single(i => i.Label == "İçerik sayfaları").Total);
        Assert.Equal(0, english.Items.Single(i => i.Label == "İçerik sayfaları").Done);
    }

    [Fact]
    public async Task Yasal_Metin_Taslagi_Olan_Dilde_Dolu_Sayilir_Olmayanda_Eksik()
    {
        await using var ctx = NewContext();
        await SeedLanguagesAsync(ctx);
        ctx.Languages.Add(new Language { Code = "ru", Name = "Rusça", IsActive = true, DisplayOrder = 3 });
        foreach (var document in LegalDrafts.Documents)
            ctx.Pages.Add(new Page { Slug = LegalDrafts.DefaultSlug(document), Title = document, LegalDocument = document, IsPublished = true });
        await ctx.SaveChangesAsync();

        var coverage = await NewService(ctx).GetCoverageAsync();
        Assert.Equal(3, coverage.Single(c => c.LanguageCode == "en").Items.Single(i => i.Label == "Yasal metinler").Done);
        Assert.Equal(0, coverage.Single(c => c.LanguageCode == "ru").Items.Single(i => i.Label == "Yasal metinler").Done);
        Assert.Contains(coverage.Single(c => c.LanguageCode == "ru").GateMissing, i => i.Label == "Yasal metinler");
    }

    [Fact]
    public async Task Yayinda_Yasal_Sayfa_Yoksa_Yasal_Kalemi_Gosterilmez()
    {
        await using var ctx = NewContext();
        await SeedLanguagesAsync(ctx);
        ctx.Pages.Add(new Page { Slug = "gizlilik", Title = "Gizlilik", LegalDocument = LegalDrafts.Privacy, IsPublished = false });
        await ctx.SaveChangesAsync();

        var coverage = await NewService(ctx).GetCoverageAsync();
        Assert.All(coverage, c => Assert.DoesNotContain(c.Items, i => i.Label == "Yasal metinler"));
    }

    // 04.10.2026: iptal koşulları — geçmemiş aktif sezon (ad; Türkçe notu varsa not da) + Türkçesi girilmiş genel not.
    [Fact]
    public async Task Iptal_Kosullari_Sezon_Adi_Notu_Ve_Genel_Not_Sayilir()
    {
        await using var ctx = NewContext();
        var (_, en) = await SeedLanguagesAsync(ctx);
        var future = DateTime.Today.AddYears(1);

        CancellationPolicy Season(string name, string? note, bool active = true, DateTime? end = null) => new()
        {
            Name = name, Note = note, IsActive = active,
            StartDate = DateTime.Today.AddYears(-2), EndDate = end ?? future
        };
        var lowNoNote = Season("Düşük Sezon", null);
        var highWithNote = Season("Yüksek Sezon", "Bayramlarda iade yok");
        var highNoteMissing = Season("Bayram", "Bayram notu");
        ctx.CancellationPolicies.AddRange(lowNoNote, highWithNote, highNoteMissing,
            Season("Pasif", null, active: false), Season("Geçmiş", null, end: DateTime.Today.AddDays(-1)));
        await ctx.SaveChangesAsync();

        ctx.CancellationPolicyTranslations.AddRange(
            new CancellationPolicyTranslation { CancellationPolicyId = lowNoNote.Id, LanguageId = en.Id, Name = "Low Season" },
            new CancellationPolicyTranslation { CancellationPolicyId = highWithNote.Id, LanguageId = en.Id, Name = "High Season", Note = "No refund on holidays" },
            new CancellationPolicyTranslation { CancellationPolicyId = highNoteMissing.Id, LanguageId = en.Id, Name = "Holiday" });
        await ctx.SaveChangesAsync();

        var settings = new Dictionary<string, string?> { [CancellationPolicySettings.ExtraNoteKey] = "Genel not" };
        var item = (await NewService(ctx, settings).GetCoverageAsync())
            .Single(c => c.LanguageCode == "en").Items.Single(i => i.Label == "İptal koşulları");

        Assert.Equal(4, item.Total);            // 3 sezon + genel not; pasif ve geçmiş sayılmaz
        Assert.Equal(2, item.Done);             // Türkçe notu olan sezonda not çevirisi şart; genel not eksik
        Assert.True(item.Gate);

        settings[CancellationPolicySettings.ExtraNoteKeyFor("en")] = "General note";
        item = (await NewService(ctx, settings).GetCoverageAsync())
            .Single(c => c.LanguageCode == "en").Items.Single(i => i.Label == "İptal koşulları");
        Assert.Equal(3, item.Done);
    }

    [Fact]
    public async Task Iptal_Sezonu_Ve_Genel_Not_Yoksa_Kalem_Gosterilmez()
    {
        await using var ctx = NewContext();
        await SeedLanguagesAsync(ctx);

        var coverage = await NewService(ctx).GetCoverageAsync();

        Assert.DoesNotContain(coverage.SelectMany(c => c.Items), i => i.Label == "İptal koşulları");
    }

    [Fact]
    public async Task Icerik_Sayfalari_Baslik_Ve_Icerik_Doluysa_Sayilir()
    {
        await using var ctx = NewContext();
        var (_, en) = await SeedLanguagesAsync(ctx);

        var page = new Page { Slug = "hakkimizda", Title = "Hakkımızda", IsPublished = true };
        ctx.Pages.Add(page);
        await ctx.SaveChangesAsync();

        ctx.PageTranslations.Add(new PageTranslation
        {
            PageId = page.Id,
            LanguageId = en.Id,
            Title = "About Us",
            Content = null                 // içerik yok → eksik
        });
        await ctx.SaveChangesAsync();

        var english = (await NewService(ctx).GetCoverageAsync()).Single(c => c.LanguageCode == "en");
        var pages = english.Items.Single(i => i.Label == "İçerik sayfaları");

        Assert.Equal(0, pages.Done);
        Assert.Equal(1, pages.Total);
    }

    [Fact]
    public async Task Pasif_Dil_Listeye_Girmez()
    {
        await using var ctx = NewContext();
        await SeedLanguagesAsync(ctx);

        ctx.Languages.Add(new Language { Code = "ar", Name = "Arapça", IsActive = false, DisplayOrder = 3 });
        await ctx.SaveChangesAsync();

        var coverage = await NewService(ctx).GetCoverageAsync();

        Assert.Equal(["tr", "en"], coverage.Select(c => c.LanguageCode));
    }

    private sealed class FakeSettings(Dictionary<string, string?> values) : ISiteSettingService
    {
        public Task<string?> GetValueAsync(string key) => Task.FromResult(values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(values));
        public Task SetValueAsync(string key, string? value) { values[key] = value; return Task.CompletedTask; }
    }
}

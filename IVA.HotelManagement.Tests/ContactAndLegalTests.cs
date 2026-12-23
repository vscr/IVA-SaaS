using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage iletişim formu (ContactMessage) ve yasal sayfa taslakları (LegalDrafts) her otel için.
public sealed class ContactAndLegalTests
{
    // ===== YASAL TASLAKLAR =====

    private static Dictionary<string, string?> Settings(params (string Key, string? Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value);

    [Fact]
    public void Cancellation_draft_follows_cancellation_policy_settings()
    {
        var days = LegalDrafts.Build(LegalDrafts.CancellationRefund, Settings(
            (CancellationPolicySettings.DefaultFreeDaysKey, "3"),
            (CancellationPolicySettings.DefaultPrepaymentNightsKey, "2")), "tr")!;
        Assert.Contains("giriş tarihinden 3 gün öncesine kadar ücretsiz", days);
        Assert.Contains("Giriş tarihine 3 günden az", days);
        Assert.Contains("**2 gecelik konaklama bedeli** ön ödeme", days);

        var en = LegalDrafts.Build(LegalDrafts.CancellationRefund, Settings((CancellationPolicySettings.DefaultFreeDaysKey, "10")), "en")!;
        Assert.Contains("up to 10 days before the check-in date", en);

        // 0 gün = giriş gününe kadar ücretsiz iptal (rezervasyon adımındaki çözümleyiciyle aynı anlam).
        var untilCheckIn = LegalDrafts.Build(LegalDrafts.CancellationRefund, Settings(
            (CancellationPolicySettings.DefaultFreeDaysKey, "0"),
            (CancellationPolicySettings.DefaultPrepaymentNightsKey, "0")), "tr")!;
        Assert.Contains("giriş gününe kadar ücretsiz", untilCheckIn);
        Assert.DoesNotContain("ön ödeme olarak alınır", untilCheckIn);

        // Ayar yoksa Heritage varsayılanları: 14 gün, 1 gece, 11 kişi grup (21 gün), en çok 3 gece no-show.
        var defaults = LegalDrafts.Build(LegalDrafts.CancellationRefund, Settings(), "tr")!;
        Assert.Contains("14 gün öncesine", defaults);
        Assert.Contains("**11 kişi ve üzeri** grup rezervasyonlarında ücretsiz iptal süresi **21 gündür**", defaults);
        Assert.Contains("en fazla **3 gecelik** bedel", defaults);
    }

    [Fact]
    public void Cancellation_draft_appends_hotel_note_in_language_or_turkish()
    {
        var settings = Settings(
            (CancellationPolicySettings.ExtraNoteKey, "Bayram dönemlerinde iade yoktur."),
            (CancellationPolicySettings.ExtraNoteKeyFor("en"), "No refunds on public holidays."));
        var tr = LegalDrafts.Build(LegalDrafts.CancellationRefund, settings, "tr")!;
        Assert.Contains("## 5. Ek Koşullar", tr);
        Assert.Contains("## 6. İletişim", tr);
        var en = LegalDrafts.Build(LegalDrafts.CancellationRefund, settings, "en")!;
        Assert.Contains("No refunds on public holidays.", en);
        Assert.DoesNotContain("Bayram", en);
        // Arapça karşılığı yoksa Türkçe not (koşul gizlenmez).
        Assert.Contains("Bayram", LegalDrafts.Build(LegalDrafts.CancellationRefund, settings, "ar"));
        Assert.DoesNotContain("Ek Koşullar", LegalDrafts.Build(LegalDrafts.CancellationRefund, Settings(), "tr"));
    }

    [Fact]
    public void Company_block_uses_site_name_and_skips_missing_registry_fields()
    {
        var text = LegalDrafts.Build(LegalDrafts.Privacy, Settings(("site_name", "Ceviz Bungalow"), ("contact_phone", "+90 555")), "tr")!;
        Assert.Contains("Ticari Ünvan: Ceviz Bungalow", text);
        Assert.Contains("Telefon: +90 555", text);
        Assert.DoesNotContain("MERSİS", text);

        var withRegistry = LegalDrafts.Build(LegalDrafts.DistanceSales, Settings(("legal_mersis", "0123")), "en")!;
        Assert.Contains("MERSIS No: 0123", withRegistry);
        Assert.StartsWith("This English text is a translation", withRegistry);
    }

    [Fact]
    public void Payment_institution_is_named_only_when_online_payment_is_on()
    {
        var iyzico = Settings(("payment_online_enabled", "true"), (LegalDrafts.PaymentProviderKey, "Iyzico"));
        foreach (var document in new[] { LegalDrafts.Privacy, LegalDrafts.DistanceSales })
        {
            Assert.Contains("iyzico Ödeme Hizmetleri A.Ş.", LegalDrafts.Build(document, iyzico, "tr"));
            Assert.Contains("iyzico Ödeme Hizmetleri A.Ş.", LegalDrafts.Build(document, iyzico, "en"));
            Assert.DoesNotContain("lisanslı ödeme kuruluşu", LegalDrafts.Build(document, iyzico, "tr"));
        }

        // Online ödeme kapalı ya da sağlayıcı bilinmiyorsa genel ifade.
        var off = Settings(("payment_online_enabled", "false"), (LegalDrafts.PaymentProviderKey, "Iyzico"));
        Assert.Contains("lisanslı ödeme kuruluşu", LegalDrafts.Build(LegalDrafts.DistanceSales, off, "tr"));
        Assert.DoesNotContain("iyzico", LegalDrafts.Build(LegalDrafts.DistanceSales, off, "tr"));
        var unknown = Settings(("payment_online_enabled", "true"));
        Assert.Contains("a licensed payment institution", LegalDrafts.Build(LegalDrafts.Privacy, unknown, "en"));
    }

    [Fact]
    public void Drafts_exist_only_for_tr_en_ar()
    {
        foreach (var document in LegalDrafts.Documents)
        {
            Assert.NotNull(LegalDrafts.Build(document, Settings(), "ar"));
            Assert.Null(LegalDrafts.Build(document, Settings(), "de"));
            Assert.True(PageSlug.IsValid(LegalDrafts.DefaultSlug(document)));
        }
    }

    // ===== İLETİŞİM FORMU + YASAL SAYFALAR (PostgreSQL, iki otel) =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Contact_messages_and_legal_pages_are_tenant_scoped()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var hotelA = Db(options, a);
        try
        {
            await hotelA.Database.MigrateAsync();
            hotelA.Tenants.AddRange(new Tenant { Id = a, Slug = "hotel-a", Name = "A" },
                new Tenant { Id = b, Slug = "hotel-b", Name = "B" });
            hotelA.Languages.AddRange(
                new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsDefault = true, IsActive = true },
                new Language { Code = "en", Name = "English", NativeName = "English", IsActive = true },
                new Language { Code = "de", Name = "Deutsch", NativeName = "Deutsch", IsActive = true });
            await hotelA.SaveChangesAsync();

            var sent = new List<(string To, string Subject, string Html)>();
            var contactA = Contact(hotelA, sent);

            // Doğrulama hatasında kayıt yok; bot tuzağı sessizce "başarılı" ama kayıt yok.
            var invalid = await contactA.SubmitAsync(new ContactMessageSubmission { Name = "", Email = "x", Message = "" }, "tr");
            Assert.False(invalid.Success);
            Assert.Equal(["AcceptPrivacy", "Email", "Message", "Name"], invalid.ErrorKeys.Keys.Order());
            Assert.True((await contactA.SubmitAsync(Valid(website: "spam"), "tr")).Success);
            Assert.Equal(0, await hotelA.ContactMessages.CountAsync());

            // Geçerli mesaj + bildirim aynı işlemde yazılır.
            Assert.True((await contactA.SubmitAsync(Valid(message: "Merhaba\n<script>x</script>"), "en")).Success);
            var saved = await hotelA.ContactMessages.SingleAsync();
            Assert.Equal("en", saved.Language);
            var outbox = await hotelA.NotificationOutbox.SingleAsync();
            Assert.Equal(NotificationOutboxKind.ContactMessage, outbox.Kind);
            Assert.Equal($"contact:{saved.Id}", outbox.IdempotencyKey);

            var inbox = await contactA.GetInboxAsync();
            Assert.Equal(1, inbox.Unread);
            Assert.Equal("Merhaba <script>x</script>", inbox.Latest.Single().Preview);

            // Kuyruk teslimatı yöneticiye HtmlEncode edilmiş e-posta gönderir.
            var delivered = await new NotificationOutboxProcessor(hotelA, NotificationDeliveryTests.Stub.For<IReservationNotificationService>(_ => Task.CompletedTask),
                new NotificationDeliveryContext(), contactA).ProcessDueAsync(default);
            Assert.Equal(1, delivered);
            var mail = Assert.Single(sent);
            Assert.Equal("owner@hotel-a.test", mail.To);
            Assert.Contains("&lt;script&gt;", mail.Html);
            Assert.DoesNotContain("<script>", mail.Html);

            // B oteli A'nın mesajını göremez, işaretleyemez, silemez.
            await using var hotelB = Db(options, b);
            var contactB = Contact(hotelB, sent);
            Assert.Equal(0, await contactB.CountUnreadAsync());
            Assert.Empty((await contactB.GetPageAsync(1, 20)).Items);
            Assert.Null(await contactB.GetByIdAsync(saved.Id));
            Assert.False(await contactB.SetReadAsync(saved.Id, true));
            Assert.False(await contactB.DeleteAsync(saved.Id));
            Assert.True(await contactA.SetReadAsync(saved.Id, true));
            Assert.Equal(0, (await contactA.GetInboxAsync()).Unread);

            // Yasal sayfalar: eksikler taslak açılır, ikinci çağrı bir şey eklemez; adres doluysa -2.
            var pagesA = new PageService(hotelA);
            var taken = await pagesA.CreateAsync(new Core.DTOs.PageEditDto { Title = "Gizlilik", Slug = "gizlilik-politikasi" });
            Assert.True(taken.Success, taken.ErrorMessage);
            Assert.Equal(3, await pagesA.CreateMissingLegalPagesAsync());
            Assert.Equal(0, await pagesA.CreateMissingLegalPagesAsync());
            var legal = (await pagesA.GetAllAsync()).Where(p => p.LegalDocument != null).ToList();
            Assert.All(legal, p => Assert.False(p.IsPublished));
            Assert.All(legal, p => Assert.True(p.ShowInFooter));
            Assert.Equal("gizlilik-politikasi-2", legal.Single(p => p.LegalDocument == LegalDrafts.Privacy).Slug);
            // Taslağı olan dilde başlık yeter (metin otomatik); taslağı olmayan dilde (de) çeviri sayılmaz.
            Assert.Contains("en", legal[0].TranslatedLanguages);
            Assert.DoesNotContain("de", legal[0].TranslatedLanguages);

            // Panel formundan kayıt yasal türü silmez.
            var edit = (await pagesA.GetForEditAsync(legal[0].Id))!;
            edit.IsPublished = true;
            Assert.True((await pagesA.UpdateAsync(edit)).Success);
            Assert.Equal(legal[0].LegalDocument, (await pagesA.GetBySlugAsync(legal[0].Slug, "en"))!.LegalDocument);

            // B'nin yasal sayfası yok; kendi taslaklarını aynı adreslerle açabilir.
            var pagesB = new PageService(hotelB);
            Assert.DoesNotContain(await pagesB.GetAllAsync(), p => p.LegalDocument != null);
            Assert.Equal(3, await pagesB.CreateMissingLegalPagesAsync());
            Assert.Contains(await pagesB.GetAllAsync(), p => p.Slug == "gizlilik-politikasi");
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await hotelA.Database.EnsureDeletedAsync();
        }
    }

    private static ContactMessageSubmission Valid(string message = "Merhaba", string? website = null) => new()
    {
        Name = "Ayşe Yılmaz", Email = "ayse@example.com", Phone = "+90 555 111 22 33",
        Message = message, AcceptPrivacy = true, Website = website
    };

    private static ContactMessageService Contact(ApplicationDbContext db, List<(string To, string Subject, string Html)> sent)
    {
        var recordingEmail = new RecordingEmail(sent);
        var mail = NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ =>
            Task.FromResult(new SmtpSettings { AdminEmail = "owner@hotel-a.test" }));
        var settings = NotificationDeliveryTests.Stub.For<ISiteSettingService>(method => method.Name switch
        {
            nameof(ISiteSettingService.GetAllAsync) => Task.FromResult(new Dictionary<string, string?> { ["site_name"] = "Hotel A" }),
            _ => null
        });
        return new ContactMessageService(db, new NotificationOutboxService(db), recordingEmail, mail, settings);
    }

    private sealed class RecordingEmail(List<(string To, string Subject, string Html)> sent) : IEmailService
    {
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            sent.Add((toEmail, subject, htmlBody));
            return Task.FromResult<(bool, string?)>((true, null));
        }

        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid id) => new(options, new TestTenant(id));

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Günlük KBS (14.11.2026) uçtan uca: gerçek MVC/çerez/antiforgery, yeni ve atılacak PostgreSQL veritabanı. KBS servisi ve pasaport
// okuyucu sahtedir (dış HTTP de kapalı): gerçek KBS'ye hiçbir şey gitmez.
// - Birden fazla oda varken oda kartından açılan form o rezervasyona kaydeder, aynı karta "2 kişiden 1'i eklendi" ile döner.
// - KBS kapalıyken kayıt/gönderim farkı ve ayar bağlantısı (otel sahibi ayar yetkilidir).
// - Toplu bildirim önizlemesi (oda + kişi), kısmen başarısız gönderim kartta, hata alan için izlenecek adım; yeniden denemede
//   yalnız başarısız olan gider.
// - Pasaport okuma sonucu okundu/kontrol gerekli/okunamadı ayrı döner; toplu eklemede satır sonucu eklenenleri ve kalanları ayırır.
public sealed class KbsDailyHttpTests
{
    private const string Daily = "/Admin/ReservationManagement/KbsDaily";
    private const string Tc = "10000000146";
    private sealed record Hotel(Guid Id, string Host, string Email);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OdaKartindanEklenenKonaklayanDogruRezervasyonaGiderVeAyniKartaDoner()
    {
        var soap = new FakeSoap();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => Fakes(s, soap, new FakeOcr()));
        var hotel = await HotelAsync(host, "kbs-kart");
        var (r101, r102, r103) = (await ReservationAsync(host, hotel, "101", ReservationStatus.CheckedIn, 2),
            await ReservationAsync(host, hotel, "102", ReservationStatus.CheckedIn, 2),
            await ReservationAsync(host, hotel, "103", ReservationStatus.Confirmed, 1));
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        var page = Decode(await IsolatedSaasHost.PageAsync(owner, Daily));
        // Bekleyen işler: kişi ve rezervasyon ayrı.
        Assert.Matches(Counter("missing", 5, 3), page);
        Assert.Matches(Counter("entry", 0, 0), page);
        // KBS kapalı: kayıt yapılır, gönderilmez; otel sahibi ayarlara doğrudan gider.
        Assert.Contains("KBS gönderimi kapalı.", page);
        Assert.Contains("kayıtlar bu panelde saklanır ama KBS'ye (Jandarma/Emniyet) gönderilmez", page);
        Assert.Contains("href=\"/Admin/Integrations#kbs\"", page);
        Assert.DoesNotContain("data-kbs-batch", page);
        // Her kartın kendi "Konaklayan ekle"si kendi rezervasyonunu açar; form kart dışında açık değil.
        foreach (var id in new[] { r101, r102, r103 })
            Assert.Contains($"href=\"{Daily}?add={id}#res-{id}\" data-kbs-open-add=\"{id}\"", page);
        Assert.Matches(@"<div id=""kbsAddHome"" hidden>\s*<section id=""kbsAddPanel""[^>]* hidden", page);
        foreach (var id in new[] { r101, r102, r103 }) Assert.DoesNotContain("id=\"kbsAddPanel\"", Slot(page, id));

        // 102'nin kartından açılır: form 102'nin altında ve 102'ye kayıtlı; 101'in altında değil.
        var opened = Decode(await IsolatedSaasHost.PageAsync(owner, $"{Daily}?add={r102}"));
        Assert.Contains("id=\"kbsAddPanel\"", Slot(opened, r102));
        Assert.DoesNotContain("id=\"kbsAddPanel\"", Slot(opened, r101));
        Assert.Equal(r102.ToString(), IsolatedSaasHost.Input(Slot(opened, r102), "ReservationId"));
        Assert.Contains("Oda <span data-kbs-add-room>102</span>", opened);
        Assert.Contains($"data-partial-targets=\"#kbsTop,#res-{r102}\"", Slot(opened, r102));

        using (var saved = await PostAsync(owner, opened, "/Admin/ReservationManagement/Guest/Add",
                   [new("ReservationId", r102.ToString()), new("DocumentType", "1"), new("DocumentNumber", Tc), new("returnUrl", Daily)]))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal($"{Daily}?add={r102}#res-{r102}", saved.Headers.Location!.OriginalString);
        }
        page = Decode(await IsolatedSaasHost.PageAsync(owner, $"{Daily}?add={r102}"));
        Assert.Equal([("success", "Oda 102: 2 kişiden 1'i eklendi.")], ToastNotificationTests.Toasts(page));
        Assert.Contains("Kimlik: 2 kişiden 1'i eklendi", Card(page, r102));
        Assert.Contains("Kimlik: 2 kişiden 0'ı eklendi", Card(page, r101));
        Assert.Contains("id=\"kbsAddPanel\"", Slot(page, r102)); // eksik kişi var: form açık kalır
        Assert.Matches(Counter("missing", 4, 3), page);
        Assert.Matches(Counter("entry", 1, 1), page);
        Assert.Contains("Giriş bekliyor (KBS kapalı)", Card(page, r102));
        Assert.Equal((0, 1), await GuestCountsAsync(host, hotel, r101, r102));

        // Hatalı numara: kayıt yok, form açık, aynı karta dönülür.
        using (var rejected = await PostAsync(owner, page, "/Admin/ReservationManagement/Guest/Add",
                   [new("ReservationId", r102.ToString()), new("DocumentType", "1"), new("DocumentNumber", "123"), new("returnUrl", Daily)]))
            Assert.Equal($"{Daily}?add={r102}#res-{r102}", rejected.Headers.Location!.OriginalString);
        page = Decode(await IsolatedSaasHost.PageAsync(owner, $"{Daily}?add={r102}"));
        Assert.Equal([("error", "T.C./Yabancı Kimlik Numarası 11 rakam olmalıdır.")], ToastNotificationTests.Toasts(page));

        // İkinci kişi: eksik kalmadı, form kapanır (adreste add yok); süzgeç korunur.
        using (var saved = await PostAsync(owner, page, "/Admin/ReservationManagement/Guest/Add",
                   [new("ReservationId", r102.ToString()), new("DocumentType", "3"), new("DocumentNumber", "P1234567"), new("FirstName", "Hans"),
                    new("LastName", "Müller"), new("CountryCode", "GERMANY"), new("BirthDate", "1990-01-02"), new("returnUrl", Daily + "?filter=missing")]))
            Assert.Equal($"{Daily}?filter=missing#res-{r102}", saved.Headers.Location!.OriginalString);
        page = Decode(await IsolatedSaasHost.PageAsync(owner, Daily + "?filter=missing"));
        Assert.Equal([("success", "Oda 102: 2 kişiden 2'si eklendi; kimlik bilgileri tamam.")], ToastNotificationTests.Toasts(page));
        Assert.Equal((0, 2), await GuestCountsAsync(host, hotel, r101, r102));
        // Süzgeç: kimliği tamamlanan kart gizli, eksik olanlar görünür.
        Assert.Matches($"<article [^>]*id=\"res-{r102}\"[^>]*hidden", page);
        Assert.DoesNotMatch($"<article [^>]*id=\"res-{r101}\"[^>]*hidden", page);
        Assert.Empty(soap.Calls);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TopluBildirimOnizlenirKismenBasarisizSonucKarttaVeYenidenDenemeYalnizBasarisizi()
    {
        var soap = new FakeSoap { FailDocument = "P7654321" };
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => Fakes(s, soap, new FakeOcr()));
        var hotel = await HotelAsync(host, "kbs-toplu");
        var r101 = await ReservationAsync(host, hotel, "101", ReservationStatus.CheckedIn, 2);
        var r102 = await ReservationAsync(host, hotel, "102", ReservationStatus.CheckedIn, 1);
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            await scope.ServiceProvider.GetRequiredService<IKbsSettingsStore>().SaveAsync(new KbsSettings
                { Enabled = true, FacilityCode = "123456", AuthorizedIdentity = Tc, Password = "synthetic-test-only" });
            var guests = scope.ServiceProvider.GetRequiredService<IReservationGuestService>();
            Assert.True((await guests.AddAsync(new ReservationGuestInputDto { ReservationId = r101, DocumentType = GuestDocumentType.TurkishIdentity, DocumentNumber = Tc })).Success);
            Assert.True((await guests.AddAsync(Passport(r101, "P7654321", "Anna", "Schmidt"))).Success);
            Assert.True((await guests.AddAsync(Passport(r102, "P1111111", "John", "Smith"))).Success);
        }
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        var page = Decode(await IsolatedSaasHost.PageAsync(owner, Daily));
        Assert.DoesNotContain("KBS gönderimi kapalı.", page);
        Assert.Matches(Counter("entry", 3, 2), page);
        // Önizleme: hangi oda, kaç kişi.
        var batch = Regex.Match(page, "<form [^>]*data-kbs-batch[^>]*>.*?</form>", RegexOptions.Singleline).Value;
        Assert.Contains("data-confirm=\"KBS girişi bildirilecek: 2 oda, 3 kişi\nOda 101: 2 kişi\nOda 102: 1 kişi\nToplam 3 kişi.\"", batch);
        Assert.Contains("Bekleyen girişleri bildir · 2 oda, 3 kişi", Regex.Replace(batch, "\\s+", " "));
        Assert.Contains("Oda 101 (2) · Oda 102 (1)", batch);
        Assert.Contains("KBS girişi bildirilecek: 2 kişi\n– T.C. kimlikli konaklayan\n– Anna Schmidt", Card(page, r101));
        Assert.Contains("KBS girişini bildir · 2 kişi", Card(page, r101));
        var ids = Regex.Matches(batch, "name=\"guestIds\" value=\"(\\d+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(3, ids.Count);

        using (var sent = await PostAsync(owner, page, "/Admin/ReservationManagement/Guest/KbsSend",
                   [new("op", "Entry"), new("returnUrl", Daily), .. ids.Select(id => new KeyValuePair<string, string>("guestIds", id))]))
            Assert.Equal(Daily, sent.Headers.Location!.OriginalString);
        Assert.Equal(3, soap.Calls.Count);
        page = Decode(await IsolatedSaasHost.PageAsync(owner, Daily));
        var toasts = ToastNotificationTests.Toasts(page);
        Assert.Equal([("warning", "KBS girişi: 2 kişi bildirildi, 1 kişi gönderilemedi (Oda 101). Ne yapılacağı kartta yazıyor.")], toasts);
        Assert.DoesNotContain(toasts, t => t.Text.Contains(Tc) || t.Text.Contains("P7654321"));

        // Kartta: başarılı/başarısız ve izlenecek adım.
        var card = Card(page, r101);
        Assert.Contains("KBS: 2 kişiden 1'i bildirildi, 1'i gönderilemedi.", card);
        Assert.Contains("Giriş gönderilemedi.</strong> Girdi hatası", card);
        Assert.Contains("Ne yapmalı: KBS bilgileri kabul etmedi. Belge no, ad soyad, uyruk ve doğum tarihini kontrol edin", card);
        Assert.Contains(">Tekrar dene</button>", card);
        // Toplu düğme sayaçla çelişmez: bekleyen giriş 0, yalnız gönderilemeyen var.
        Assert.Contains("Gönderilemeyen girişleri yeniden dene · 1 oda, 1 kişi", Regex.Replace(page, "\\s+", " "));
        Assert.Contains("Giriş bildirildi", card);
        Assert.Contains("KBS: 1 kişiden 1'i bildirildi.", Card(page, r102));
        Assert.Matches(Counter("failed", 1, 1), page);
        Assert.Matches(Counter("entry", 0, 0), page);
        Assert.DoesNotContain("P7654321", page);
        Assert.Contains("•••• 4321", card);

        // Yeniden: aynı üç kişi istense de yalnız başarısız olan gider (diğerlerinin girişi bildirildi).
        soap.FailDocument = null;
        using (var retry = await PostAsync(owner, page, "/Admin/ReservationManagement/Guest/KbsSend",
                   [new("op", "Entry"), new("cardId", r101.ToString()), new("returnUrl", Daily), .. ids.Select(id => new KeyValuePair<string, string>("guestIds", id))]))
            Assert.Equal($"{Daily}#res-{r101}", retry.Headers.Location!.OriginalString);
        Assert.Equal(4, soap.Calls.Count);
        Assert.Equal("P7654321", soap.Calls[^1]);
        page = Decode(await IsolatedSaasHost.PageAsync(owner, Daily));
        Assert.Equal([("success", "Oda 101: KBS girişi bildirildi. 2 kişi zaten bildirilmişti, tekrar gönderilmedi.")], ToastNotificationTests.Toasts(page));
        Assert.Contains("KBS: 2 kişiden 2'si bildirildi.", Card(page, r101));
        Assert.Matches(Counter("failed", 0, 0), page);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PasaportOkumaSonucuAyriDonerVeToplamEklemeKalanSatirlariAyirir()
    {
        var ocr = new FakeOcr();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => Fakes(s, new FakeSoap(), ocr));
        var hotel = await HotelAsync(host, "kbs-pasaport");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic OCR", [ModuleKeys.PassportOcr]);
        var r101 = await ReservationAsync(host, hotel, "101", ReservationStatus.CheckedIn, 3);
        var r102 = await ReservationAsync(host, hotel, "102", ReservationStatus.CheckedIn, 2);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        var page = Decode(await IsolatedSaasHost.PageAsync(owner, $"{Daily}?add={r101}"));
        var slot = Slot(page, r101);
        foreach (var group in new[] { "fail", "warn", "ok" }) Assert.Contains($"data-group=\"{group}\"", slot);
        Assert.Contains("Okunamadı <span data-count></span><small>Bilgileri pasaporttan elle yazın ya da satırı kaldırın.</small>", slot);
        Assert.Contains("/js/pages/admin-kbs-daily.js", page);

        var results = new List<JsonElement>();
        foreach (var kind in new byte[] { 1, 2, 3 })
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent(IsolatedSaasHost.Input(page, "__RequestVerificationToken")), "__RequestVerificationToken" }
            };
            var file = new ByteArrayContent([kind, 0, 0, 0]);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(file, "file", $"pasaport-{kind}.jpg");
            using var response = await owner.PostAsync("/Admin/ReservationManagement/Guest/OcrPassport", form);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            results.Add(JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync()));
        }
        Assert.Equal(3, ocr.Calls);
        // Betik bu alanlara göre ayırır (okundu / kontrol gerekli / okunamadı).
        Assert.True(results[0].GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, results[0].GetProperty("warning").ValueKind);
        Assert.True(results[1].GetProperty("success").GetBoolean());
        Assert.StartsWith("Bazı alanlar okunamadı", results[1].GetProperty("warning").GetString());
        Assert.False(results[2].GetProperty("success").GetBoolean());
        Assert.StartsWith("Pasaport MRZ bölgesi okunamadı.", results[2].GetProperty("error").GetString());

        // Toplu ekleme: kullanıcının elle doldurduğu (okunamayan) satır ve okunan satır eklenir; hatalı belge numaralı satır
        // eklenmez, sonucu satır sırasıyla döner ki ekran yalnız onu düzeltmeleriyle tutsun.
        var rows = JsonSerializer.Serialize(new object[]
        {
            new { FirstName = "Elle", LastName = "Yazildi", DocumentNumber = "X1234567", CountryCode = "GERMANY", BirthDate = "1991-02-03" },
            new { FirstName = "Hans", LastName = "Kurz", DocumentNumber = "P1", CountryCode = "GERMANY", BirthDate = "1990-01-02" },
            new { FirstName = "John", LastName = "Smith", DocumentNumber = "123456789", CountryCode = "GERMANY", BirthDate = "1985-01-01" }
        });
        using (var added = await PostAsync(owner, page, "/Admin/ReservationManagement/Guest/AddBatch",
                   [new("reservationId", r101.ToString()), new("guestsJson", rows)], partial: false))
        {
            var body = JsonSerializer.Deserialize<JsonElement>(await added.Content.ReadAsStringAsync());
            Assert.Equal((2, 1), (body.GetProperty("added").GetInt32(), body.GetProperty("failed").GetInt32()));
            var perRow = body.GetProperty("results").EnumerateArray()
                .Select(r => (r.GetProperty("index").GetInt32(), r.GetProperty("ok").GetBoolean(), r.GetProperty("error").GetString())).ToList();
            Assert.Equal([(0, true, null), (1, false, "Geçerli bir pasaport/belge numarası girin."), (2, true, null)], perRow);
        }
        Assert.Equal((2, 0), await GuestCountsAsync(host, hotel, r101, r102));
        page = Decode(await IsolatedSaasHost.PageAsync(owner, $"{Daily}?add={r101}"));
        Assert.Contains("Kimlik: 3 kişiden 2'si eklendi", Card(page, r101));
        Assert.Contains("id=\"kbsAddPanel\"", Slot(page, r101));

        // Düzeltilen satır sonra eklenir.
        using (var fixedRow = await PostAsync(owner, page, "/Admin/ReservationManagement/Guest/AddBatch",
                   [new("reservationId", r101.ToString()), new("guestsJson", JsonSerializer.Serialize(new[]
                   { new { FirstName = "Hans", LastName = "Kurz", DocumentNumber = "P1234560", CountryCode = "GERMANY", BirthDate = "1990-01-02" } }))], partial: false))
            Assert.Equal(1, JsonSerializer.Deserialize<JsonElement>(await fixedRow.Content.ReadAsStringAsync()).GetProperty("added").GetInt32());
        Assert.Equal((3, 0), await GuestCountsAsync(host, hotel, r101, r102));
    }

    // ---------- yardımcılar ----------

    private static string Decode(string html) => WebUtility.HtmlDecode(html);

    private static Regex Counter(string key, int people, int reservations) => new(
        $"<a class=\"kbs-count kbs-count--{key} [^\"]*\"[^>]*>\\s*<span class=\"kbs-count-label\">.*?</span>\\s*" +
        $"<span class=\"kbs-count-num\">{people} <small>kişi</small></span>\\s*<span class=\"kbs-count-sub\">{reservations} rezervasyon</span>",
        RegexOptions.Singleline);

    private static string Card(string html, int id)
    {
        var start = html.IndexOf($"id=\"res-{id}\"", StringComparison.Ordinal);
        Assert.True(start > 0, $"Kart #{id} yok.");
        return html[start..html.IndexOf("</article>", start, StringComparison.Ordinal)];
    }

    private static string Slot(string html, int id)
    {
        var start = html.IndexOf($"data-add-slot=\"{id}\"", StringComparison.Ordinal);
        Assert.True(start > 0, $"Kart #{id} ekleme yeri yok.");
        var end = html.IndexOf("data-res-wrap=", start, StringComparison.Ordinal);
        var section = html.IndexOf("</section>\n        </div>", start, StringComparison.Ordinal);
        var home = html.IndexOf("id=\"kbsAddHome\"", start, StringComparison.Ordinal);
        var stop = new[] { end, home }.Where(i => i > 0).DefaultIfEmpty(html.Length).Min();
        return html[start..stop];
    }

    private static ReservationGuestInputDto Passport(int reservationId, string number, string first, string last) => new()
    {
        ReservationId = reservationId, DocumentType = GuestDocumentType.Passport, DocumentNumber = number, FirstName = first, LastName = last,
        CountryCode = "GERMANY", BirthDate = new DateTime(1990, 1, 2)
    };

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string pageHtml, string action,
        List<KeyValuePair<string, string>> fields, bool partial = true)
    {
        fields.Add(new("__RequestVerificationToken", IsolatedSaasHost.Input(pageHtml, "__RequestVerificationToken")));
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (partial) request.Headers.Add("X-Partial-Submit", "1");
        return await client.SendAsync(request);
    }

    private static void Fakes(IServiceCollection services, FakeSoap soap, FakeOcr ocr)
    {
        services.RemoveAll<IKbsSoapClient>();
        services.AddSingleton<IKbsSoapClient>(soap);
        services.RemoveAll<IPassportOcrService>();
        services.AddSingleton<IPassportOcrService>(ocr);
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope;
    }

    private static async Task<(int, int)> GuestCountsAsync(IsolatedSaasHost host, Hotel hotel, int first, int second)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return (await db.ReservationGuests.CountAsync(g => g.ReservationId == first), await db.ReservationGuests.CountAsync(g => g.ReservationId == second));
    }

    private static async Task<int> ReservationAsync(IsolatedSaasHost host, Hotel hotel, string roomCode, ReservationStatus status, int people)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var room = await db.Rooms.FirstOrDefaultAsync(r => r.RoomCode == roomCode);
        if (room == null)
        {
            room = new Room { Name = "Synthetic " + roomCode, RoomCode = roomCode, IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1000 };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
        }
        var day = DateTime.SpecifyKind(DateTime.Today, DateTimeKind.Unspecified);
        var reservation = new Reservation
        {
            RoomId = room.Id, GuestName = "Synthetic " + roomCode, GuestCount = people, TotalPrice = 1000, Currency = "TL",
            CheckInDate = day, CheckOutDate = day.AddDays(2), Status = status
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation.Id;
    }

    private static async Task<Hotel> HotelAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
            slug, "Synthetic " + slug, slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        return new(result.Tenant.Id, domain.Host, slug + "@example.test");
    }

    // Sahte KBS: belge numarasına göre başarısız; çağrılan belge numaraları kaydedilir (gerçek servise gidilmez).
    private sealed class FakeSoap : IKbsSoapClient
    {
        public string? FailDocument { get; set; }
        public List<string> Calls { get; } = [];

        private Task<KbsServiceResult> Answer(string document)
        {
            lock (Calls) Calls.Add(document);
            return Task.FromResult(document == FailDocument ? new KbsServiceResult(false, 107, "Girdi hatası") : new KbsServiceResult(true, 100, "Başarılı"));
        }

        public Task<KbsServiceResult> SendEntryAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
            string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default) => Answer(documentNumber);
        public Task<KbsServiceResult> SendExitAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
            string documentNumber, DateTime exitAt, CancellationToken cancellationToken = default) => Answer(documentNumber);
        public Task<KbsServiceResult> SendUpdateAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
            string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default) => Answer(documentNumber);
    }

    // Sahte pasaport okuyucu: dosyanın ilk baytı 1 → okundu, 2 → kontrol gerekli, 3 → okunamadı.
    private sealed class FakeOcr : IPassportOcrService
    {
        public int Calls { get; private set; }
        public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<PassportOcrResultDto> ExtractAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(fileBytes.FirstOrDefault() switch
            {
                1 => new PassportOcrResultDto { Success = true, FirstName = "John", LastName = "Smith", DocumentNumber = "123456789", CountryCode = "GERMANY", CountryName = "GERMANY (Deutschland)", BirthDate = new DateTime(1985, 1, 1) },
                2 => new PassportOcrResultDto { Success = true, FirstName = "Jane", LastName = "Doe", DocumentNumber = "AB1234567", Warning = "Bazı alanlar okunamadı: uyruk (kod: XXX)." },
                _ => new PassportOcrResultDto { Success = false, Error = "Pasaport MRZ bölgesi okunamadı. Fotoğrafı yeniden çekin." }
            });
        }

        public Task<(bool Ok, string? TcNumber, string? Error)> ExtractTcNumberAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default) =>
            Task.FromResult((false, (string?)null, (string?)"Sahte okuyucu."));
    }
}

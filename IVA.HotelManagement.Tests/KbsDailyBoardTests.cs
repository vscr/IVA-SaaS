using System.Security.Claims;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Günlük KBS (14.11.2026): bekleyen işler sayaçları (kişi ve rezervasyon ayrı, giriş/çıkış ayrı, gönderilemeyen), kartın sıradaki
// işlemi, toplu bildirime girenler, hata alan kayıt için izlenecek adım, kayıttan sonra karta dönüş ve Türkçe sayı metinleri.
// Sahte veriyle; KBS servisine hiçbir istek gitmez. HTTP akışı: KbsDailyHttpTests.
public sealed class KbsDailyBoardTests
{
    private static readonly DateTime Today = new(2026, 11, 14);

    private static ReservationListDto Res(int id, string room, int inDays, int outDays, ReservationStatus status, int people) => new()
    {
        Id = id, RoomCode = room, RoomName = "Oda " + room, GuestName = "Misafir " + room, GuestCount = people,
        CheckInDate = Today.AddDays(inDays), CheckOutDate = Today.AddDays(outDays), StatusRaw = status.ToString(), Status = status.ToString()
    };

    private static ReservationGuestDto Guest(int id, int reservation, bool entered = false, bool exited = false, string? lastOp = null,
        bool? lastOk = null, int? code = null, string? message = null, KbsNotificationStatus status = KbsNotificationStatus.NotSent) => new()
    {
        Id = id, ReservationId = reservation, FirstName = "Ad" + id, LastName = "Soyad", DocumentType = GuestDocumentType.Passport,
        MaskedDocumentNumber = "•••• 000" + id, KbsEntryAt = entered ? Today.AddHours(-3) : null, KbsExitAt = exited ? Today : null,
        LastKbsOperation = lastOp ?? (entered ? "Entry" : null), LastKbsSuccess = lastOk ?? (entered ? true : null),
        KbsLastErrorCode = code, KbsLastMessage = message, KbsStatus = status
    };

    // 101 konaklıyor (2 kişi, 1 eklendi) · 102 bugün giriş (2 kişi: biri bekliyor, birinin girişi KBS'den döndü) · 103 bugün çıkış
    // (girişi bildirildi) · 104 bugün çıkış (birinin çıkışı gönderilemedi, diğeri bekliyor) · 105 bugün giriş, kimlik yok ·
    // 106 bugün giriş, kaydı var ama girişi yapılmadı.
    private static KbsDailyBoard Board(bool kbsEnabled = true, bool canEdit = true)
    {
        var items = new List<ReservationListDto>
        {
            Res(1, "101", -2, 1, ReservationStatus.CheckedIn, 2),
            Res(2, "102", 0, 2, ReservationStatus.CheckedIn, 2),
            Res(3, "103", -3, 0, ReservationStatus.CheckedIn, 1),
            Res(4, "104", -2, 0, ReservationStatus.CheckedIn, 2),
            Res(5, "105", 0, 3, ReservationStatus.Confirmed, 3),
            Res(6, "106", 0, 1, ReservationStatus.Confirmed, 1),
            Res(7, "107", 2, 4, ReservationStatus.Confirmed, 2) // gelecek: hiçbir bölüme girmez
        };
        var guests = new Dictionary<int, IReadOnlyList<ReservationGuestDto>>
        {
            [1] = [Guest(11, 1, entered: true)],
            [2] = [Guest(21, 2), Guest(22, 2, lastOp: "Entry", lastOk: false, code: 107, message: "Girdi hatası", status: KbsNotificationStatus.Error)],
            [3] = [Guest(31, 3, entered: true)],
            [4] = [Guest(41, 4, entered: true, lastOp: "Exit", lastOk: false, message: "KBS servisine bağlanılamadı.", status: KbsNotificationStatus.EntrySent),
                   Guest(42, 4, entered: true)],
            [6] = [Guest(61, 6)]
        };
        return KbsDailyBoard.Build(items, guests, Today.AddHours(10), kbsEnabled, canEdit);
    }

    [Fact]
    public void Sayaclar_kisi_ve_rezervasyonu_ayirir_giris_cikis_ve_gonderilemeyen_ayri()
    {
        var board = Board();
        Assert.Equal(6, board.Cards.Count);
        Assert.Equal(new KbsCount(4, 2), board.Missing);        // 101'de 1, 105'te 3 kişi
        Assert.Equal(new KbsCount(2, 2), board.EntryPending);   // 102 ve 106'da birer kişi (başarısız olan sayılmaz)
        Assert.Equal(new KbsCount(2, 2), board.ExitPending);    // 103 ve 104'te birer kişi
        Assert.Equal(new KbsCount(2, 2), board.Failed);         // 102 giriş, 104 çıkış
        Assert.False(board.NothingPending);
        Assert.Equal(new[] { 1 }, board.Stay.Select(c => c.Id));
        Assert.Equal(new[] { 2, 5, 6 }, board.Arrivals.Select(c => c.Id));
        Assert.Equal(new[] { 3, 4 }, board.Departures.Select(c => c.Id));

        // Giriş ve çıkış durumu ayrı.
        var failedExit = board.Find(4)!.Guests[0];
        Assert.Equal((KbsStep.Sent, KbsStep.Failed), (failedExit.Entry, failedExit.Exit));
        Assert.Equal(("Giriş bildirildi", "Çıkış gönderilemedi"), (failedExit.EntryText, failedExit.ExitText(Today)));
        var staying = board.Find(1)!.Guests[0];
        Assert.Equal(("Giriş bildirildi", "Çıkış 15.11"), (staying.EntryText, staying.ExitText(Today.AddDays(1))));

        // Süzgeç: kart birden çok işe girebilir.
        Assert.Equal(new[] { "entry", "failed" }, board.Find(2)!.Flags);
        Assert.Equal(new[] { 2, 4 }, board.Cards.Where(c => KbsDailyBoard.Matches(c, "failed")).Select(c => c.Id));
        Assert.Equal("failed", KbsDailyBoard.NormalizeFilter(" FAILED "));
        Assert.Null(KbsDailyBoard.NormalizeFilter("<script>"));
    }

    [Fact]
    public void Kart_o_an_yapilabilecek_islemi_one_cikarir()
    {
        var board = Board();
        Assert.Equal(KbsPrimaryAction.AddGuest, board.Find(1)!.Primary);
        Assert.Equal("2 kişiden 1'i eklendi", board.Find(1)!.AddedText);
        var arrival = board.Find(2)!;
        Assert.Equal(KbsPrimaryAction.Entry, arrival.Primary);
        Assert.Equal(new[] { 21, 22 }, arrival.EntryTargets.Select(g => g.Id)); // başarısız olan da yeniden gönderilir
        Assert.Equal(KbsPrimaryAction.Exit, board.Find(3)!.Primary);
        Assert.Equal(new[] { 41, 42 }, board.Find(4)!.DueExitTargets.Select(g => g.Id));
        Assert.Equal(KbsPrimaryAction.AddGuest, board.Find(5)!.Primary);
        Assert.Equal(KbsPrimaryAction.CheckIn, board.Find(6)!.Primary);
        Assert.Equal("Misafir gelince girişini yapın; KBS girişi otomatik bildirilir.", board.Find(6)!.Hint(canEdit: true, autoNotify: true));

        // Kartın son bildirim sonucu.
        Assert.Equal("KBS: 2 kişiden 1'i gönderilemedi.", arrival.ResultText);
        Assert.Equal("KBS: 2 kişiden 1'i bildirildi, 1'i gönderilemedi.", board.Find(4)!.ResultText);
        Assert.Null(board.Find(6)!.ResultText);

        // Toplu bildirim önizlemesi: giriş yalnız girişi yapılmış rezervasyonlar, çıkış yalnız çıkış günü gelmişler.
        Assert.Equal(new[] { 2 }, board.EntryBatch.Select(c => c.Id));
        Assert.Equal(new[] { 3, 4 }, board.ExitBatch.Select(c => c.Id));
        Assert.Equal(3, board.ExitBatch.Sum(c => c.DueExitTargets.Count));

        // Gönderilecekler sunucuda yeniden süzülür: girişi bildirilmiş ya da girişi yapılmamış rezervasyondaki kişi gitmez.
        Assert.Equal(new[] { 21, 22 }, board.Targets(KbsOperation.Entry, [11, 21, 22, 61, 999]).Select(t => t.Guest.Id));
        Assert.Equal(new[] { 11, 31 }, board.Targets(KbsOperation.Exit, [11, 31, 21]).Select(t => t.Guest.Id)); // 11: erken çıkış (tekil)
    }

    [Fact]
    public void Hata_alan_kayit_icin_izlenecek_adim_yazilir()
    {
        var board = Board();
        var rejected = board.Find(2)!.Guests[1].NextStep!;
        Assert.Contains("Belge no, ad soyad, uyruk ve doğum tarihini kontrol edin", rejected.Text);
        Assert.False(rejected.NeedsSettings);
        var offline = board.Find(4)!.Guests[0].NextStep!;
        Assert.Contains("Birkaç dakika sonra \"Tekrar dene\"", offline.Text);
        Assert.Null(board.Find(4)!.Guests[1].NextStep);

        Assert.True(KbsNextStep.For(KbsOperation.Entry, 108, "Yetki hatası").NeedsSettings);
        Assert.True(KbsNextStep.For(KbsOperation.Entry, null, "KBS tesis kodu yapılandırılmamış.").NeedsSettings);
        Assert.Contains("İki dakika sonra", KbsNextStep.For(KbsOperation.Exit, null,
            "Bu konaklayan için başka bir KBS işlemi devam ediyor veya durum değişmiş.").Text);
        Assert.Contains("giriş kaydı bulunamadı", KbsNextStep.For(KbsOperation.Exit, 101, null).Text);
    }

    [Fact]
    public void KBS_kapaliyken_kayit_ile_gonderim_farki_kartta_yazar()
    {
        var board = Board(kbsEnabled: false);
        var arrival = board.Find(2)!;
        Assert.Equal(KbsPrimaryAction.None, arrival.Primary);
        Assert.Equal("Giriş bekliyor (KBS kapalı)", arrival.Guests[0].EntryText);
        Assert.Equal("Kayıtlar hazır; KBS bağlantısı açılınca bildirilir.", arrival.Hint(canEdit: true, autoNotify: false));
        Assert.Empty(board.EntryBatch);
        Assert.Empty(board.ExitBatch);
        Assert.Empty(board.Targets(KbsOperation.Entry, [21, 22]));
        Assert.Equal(new KbsCount(2, 2), board.EntryPending); // bekleyen iş görünür kalır
        // Ekleme KBS'ye bağlı değil.
        Assert.Equal(KbsPrimaryAction.AddGuest, board.Find(5)!.Primary);

        // Yetkisi olmayan: işlem düğmesi yok, eksik kişi yazılır.
        var readOnly = Board(canEdit: false);
        Assert.Equal(KbsPrimaryAction.None, readOnly.Find(1)!.Primary);
        Assert.Equal("Kimlik bilgisi eksik: 1 kişi.", readOnly.Find(1)!.Hint(canEdit: false, autoNotify: false));
    }

    [Theory]
    [InlineData(0, "'ı")] [InlineData(1, "'i")] [InlineData(2, "'si")] [InlineData(3, "'ü")] [InlineData(4, "'ü")]
    [InlineData(5, "'i")] [InlineData(6, "'sı")] [InlineData(7, "'si")] [InlineData(8, "'i")] [InlineData(9, "'u")]
    [InlineData(10, "'u")] [InlineData(12, "'si")] [InlineData(20, "'si")] [InlineData(30, "'u")] [InlineData(40, "'ı")]
    [InlineData(50, "'si")] [InlineData(60, "'ı")] [InlineData(70, "'i")] [InlineData(80, "'i")] [InlineData(90, "'ı")]
    [InlineData(100, "'ü")] [InlineData(1000, "'i")]
    public void Turkce_sayi_eki(int n, string suffix) => Assert.Equal(suffix, KbsText.Possessive(n));

    [Fact]
    public void Eklenen_ve_gonderilen_icin_sonuc_metinleri()
    {
        Assert.Equal("Oda 102: 2 kişiden 1'i eklendi.", KbsText.GuestAdded("102", 2, 1));
        Assert.Equal("Oda 102: 2 kişiden 2'si eklendi; kimlik bilgileri tamam.", KbsText.GuestAdded("102", 2, 2));
        Assert.Equal("Oda 102: 3 kişi eklendi (rezervasyonda 2 kişi).", KbsText.GuestAdded("102", 2, 3));

        KbsServiceResult Ok() => new(true, 100, "Başarılı");
        KbsServiceResult Fail(int? code, string message) => new(false, code, message);
        Assert.Equal(("WarningMessage", "KBS girişi: 2 kişi bildirildi, 1 kişi gönderilemedi (Oda 101). Ne yapılacağı kartta yazıyor."),
            KbsText.SendSummary(KbsOperation.Entry, [("101", Ok()), ("101", Fail(107, "Girdi hatası")), ("102", Ok())], 0));
        Assert.Equal(("SuccessMessage", "KBS girişi: 2 odada 3 kişi bildirildi."),
            KbsText.SendSummary(KbsOperation.Entry, [("101", Ok()), ("101", Ok()), ("102", Ok())], 0));
        Assert.Equal(("SuccessMessage", "Oda 101: 2 kişinin KBS çıkışı bildirildi. 1 kişi zaten bildirilmişti, tekrar gönderilmedi."),
            KbsText.SendSummary(KbsOperation.Exit, [("101", Ok()), ("101", Ok())], 1));
        Assert.Equal(("SuccessMessage", "Oda 101: KBS çıkışı bildirildi."), KbsText.SendSummary(KbsOperation.Exit, [("101", Ok())], 0));
        Assert.Equal(("ErrorMessage", "Oda 101: KBS girişi gönderilemedi. KBS servisine bağlanılamadı. Ne yapılacağı kartta yazıyor."),
            KbsText.SendSummary(KbsOperation.Entry, [("101", Fail(null, "KBS servisine bağlanılamadı."))], 0));
        Assert.Equal("WarningMessage", KbsText.SendSummary(KbsOperation.Entry, [], 2).Key);
    }

    [Fact]
    public void Kayittan_sonra_ayni_karta_ve_suzgece_donulur()
    {
        static bool Local(string url) => url.StartsWith('/') && !url.StartsWith("//");
        const string daily = ReservationManagementController.KbsDailyPath;
        Assert.Equal(daily + "?filter=failed&add=5#res-5", ReservationManagementController.KbsReturnUrl(daily + "?filter=failed", 5, true, Local));
        Assert.Equal(daily + "#res-5", ReservationManagementController.KbsReturnUrl(null, 5, false, Local));
        Assert.Equal(daily + "?add=5#res-5", ReservationManagementController.KbsReturnUrl(daily + "?filter=%3Cscript%3E#x", 5, true, Local));
        Assert.Equal(daily + "#res-5", ReservationManagementController.KbsReturnUrl("https://evil.example/kbs", 5, false, Local));
        Assert.Equal(daily, ReservationManagementController.KbsReturnUrl(daily, null, true, Local));
        Assert.Equal("/Admin/ReservationManagement/Detail/5", ReservationManagementController.KbsReturnUrl("/Admin/ReservationManagement/Detail/5", 5, false, Local));
    }

    // KBS kapalıyken ayar bağlantısı yalnız ayar yetkisi olana: denetleyici yetkiyi okur, görünüm bağlantıyı yalnız o zaman çizer.
    [Theory]
    [InlineData("Admin", false, true)]
    [InlineData("Manager", true, true)]
    [InlineData("Manager", false, false)]
    public async Task KBS_ayar_baglantisi_yalniz_ayar_yetkisi_olana(string role, bool managerHasSettings, bool expected)
    {
        var services = new ServiceCollection()
            .AddSingleton<IReservationGuestService>(new FakeGuests())
            .AddSingleton<IKbsSettingsStore>(new OffStore())
            .BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.Name, "u")], "Test"))
        };
        var controller = new ReservationManagementController(null!, null!, null!, null!, null!, null!, null!,
            new Permissions(managerHasSettings))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };

        var view = Assert.IsType<ViewResult>(await controller.KbsDaily());
        var board = Assert.IsType<KbsDailyBoard>(view.Model);
        Assert.False(board.KbsEnabled);
        Assert.Equal(expected, (bool)controller.ViewBag.CanEditSettings);
        Assert.True((bool)controller.ViewBag.CanEdit);

        var source = File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", "Views", "Admin", "Reservations", "KbsDaily.cshtml"));
        Assert.Equal(2, Regex.Matches(source, "href=\"@settingsUrl\"").Count);
        Assert.Matches(new Regex("@if \\(canEditSettings\\)\\s*\\{\\s*<a [^>]*href=\"@settingsUrl\"[^>]*>[^<]*<i[^>]*></i> KBS ayarlarını aç</a>\\s*\\}\\s*else\\s*\\{\\s*<span class=\"kbs-off-note\">KBS bağlantısını otel yöneticisi açabilir.</span>"), source);
        Assert.Matches(new Regex("@if \\(next\\.NeedsSettings && canEditSettings\\)\\s*\\{\\s*<a href=\"@settingsUrl\">KBS ayarlarını aç</a>"), source);
        Assert.Contains("kayıtlar bu panelde saklanır ama KBS'ye (Jandarma/Emniyet) gönderilmez", source);
    }

    private sealed class Permissions(bool settings) : IPermissionService
    {
        public Task<bool> HasPermissionAsync(string roleName, string permissionKey) =>
            Task.FromResult(permissionKey != "settings.edit" || settings);
        public Task<List<Core.Entities.Permission>> GetAllPermissionsAsync() => throw new NotSupportedException();
        public Task<List<Core.Entities.RolePermission>> GetRolePermissionsAsync(string roleName) => throw new NotSupportedException();
        public Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted) => throw new NotSupportedException();
        public Task ResetRolePermissionsToDefaultsAsync(string roleName) => throw new NotSupportedException();
        public Task SeedPermissionsAsync() => throw new NotSupportedException();
    }

    private sealed class OffStore : IKbsSettingsStore
    {
        public Task<KbsSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(new KbsSettings());
        public Task SaveAsync(KbsSettings settings, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeGuests : IReservationGuestService
    {
        public Task<List<ReservationListDto>> GetDailyAsync(DateTime day) =>
            Task.FromResult(new List<ReservationListDto>
            {
                new() { Id = 1, RoomCode = "101", GuestName = "Misafir", GuestCount = 2, CheckInDate = day.Date, CheckOutDate = day.Date.AddDays(2), StatusRaw = "CheckedIn" }
            });
        public Task<IReadOnlyList<ReservationGuestDto>> GetByReservationAsync(int reservationId) => Task.FromResult<IReadOnlyList<ReservationGuestDto>>([]);
        public Task<Dictionary<int, (GuestDocumentType Type, string Number)>> GetIdentityNumbersAsync(IReadOnlyCollection<int> reservationIds) =>
            Task.FromResult(new Dictionary<int, (GuestDocumentType Type, string Number)>());
        public Task<(bool Success, string? Error)> AddAsync(ReservationGuestInputDto dto) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> UpdateAsync(int guestId, ReservationGuestInputDto dto) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> DeleteAsync(int guestId) => throw new NotSupportedException();
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}

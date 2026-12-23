using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage KBS-4: pasaport MRZ ve T.C. kimlik okuma (Google Vision metninden alanlar), toplu ekleme. SaaS: otelin Vision anahtarı
// (platform girer) ya da platform hesabı, otel bazında "Pasaport/kimlik okuma" modülü; kapalıyken uç noktalar Vision'a gitmeden
// reddeder. Anahtar/yedek sırası ve otel ayrımı GoogleVisionKeyTests'te.
public sealed class PassportOcrTests
{
    private const string Mrz = "PASAPORT\nP<GBRSMITH<<JOHN<PAUL<<<<<<<<<<<<<<<<<<<<<<<\n1234567897GBR8501014M3001012<<<<<<<<<<<<<<08";

    [Fact]
    public void Mrz_metninden_alanlar_ve_KBS_ulkesi()
    {
        var result = PassportOcrService.FromText(Mrz);
        Assert.True(result.Success);
        Assert.Equal(("John Paul", "Smith", "123456789", "GBR", new DateTime(1985, 1, 1)),
            (result.FirstName, result.LastName, result.DocumentNumber, result.NationalityCode, result.BirthDate));
        Assert.NotNull(result.CountryCode);
        Assert.Equal(KbsCountries.NameByCode(result.CountryCode), result.CountryName);
        Assert.Null(result.Warning);
    }

    [Fact]
    public void Eksik_alanlar_uyarilir_ve_MRZ_yoksa_ipucu_verilir()
    {
        // OCR guillemet okuması düzeltilir; uyruk eşlenmezse uyarı.
        var partial = PassportOcrService.FromText("P«XXXDOE««JANE««««««««\nAB12345670XXX9001017F3001012<<<<<<<<<<<<<<08");
        Assert.True(partial.Success);
        Assert.Equal(("Jane", "Doe", "AB1234567"), (partial.FirstName, partial.LastName, partial.DocumentNumber));
        Assert.Contains("uyruk (kod: XXX)", partial.Warning);

        var none = PassportOcrService.FromText("REPUBLIC OF NOWHERE\nPASSPORT\nX<<<< bulanık");
        Assert.False(none.Success);
        Assert.StartsWith("Pasaport MRZ bölgesi okunamadı.", none.Error);
        Assert.False(PassportOcrService.FromText("  ").Success);
    }

    [Theory]
    [InlineData("TC KİMLİK NO 10000000146 ADI AYŞE", "10000000146")]
    [InlineData("T.C. Kimlik No: 100 000 001 46", "10000000146")]
    [InlineData("12345678901 geçersiz", null)]
    public void Kimlik_kartindan_TC_no(string text, string? expected) => Assert.Equal(expected, TcKimlik.TryExtract(text));

    [Fact]
    public async Task Uc_noktalar_modul_ve_dosya_denetimi_toplu_ekleme()
    {
        var ocr = new FakeOcr();
        var guests = new FakeGuests();
        var modules = new FakeModules();
        ReservationManagementController Create()
        {
            var http = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton<IPassportOcrService>(ocr).AddSingleton<IModuleService>(modules)
                    .AddSingleton<IReservationGuestService>(guests).BuildServiceProvider()
            };
            return new ReservationManagementController(null!, null!, null!, null!, null!, null!, null!, null!)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
        }
        static IFormFile File(string type, int size = 10) =>
            new FormFile(new MemoryStream(new byte[size]), 0, size, "file", "p.jpg") { Headers = new HeaderDictionary(), ContentType = type };
        static JsonElement Body(IActionResult r) => JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(r).Value);

        // Modül kapalı: Vision'a gidilmez.
        Assert.Equal("Pasaport okuma bu otel için açık değil.", Body(await Create().OcrPassport(File("image/jpeg"))).GetProperty("Error").GetString());
        Assert.Equal("Kimlik okuma bu otel için açık değil.", Body(await Create().OcrTc(File("image/jpeg"))).GetProperty("error").GetString());
        modules.On = true;
        ocr.Configured = false;
        Assert.Equal("Pasaport okuma bu otel için açık değil.", Body(await Create().OcrPassport(File("image/jpeg"))).GetProperty("Error").GetString());
        ocr.Configured = true;
        Assert.Equal(0, ocr.Calls);

        // Dosya denetimi.
        Assert.Equal("Dosya seçilmedi.", Body(await Create().OcrPassport(null)).GetProperty("Error").GetString());
        Assert.Equal("Yalnızca görüntü (JPG/PNG) veya PDF yükleyin.", Body(await Create().OcrPassport(File("text/html"))).GetProperty("Error").GetString());
        Assert.Equal("Dosya 12 MB'tan büyük olamaz.",
            Body(await Create().OcrTc(File("image/png", (int)ReservationManagementController.OcrMaxFileBytes + 1))).GetProperty("error").GetString());
        Assert.Equal(0, ocr.Calls);

        Assert.Equal("Smith", Body(await Create().OcrPassport(File("image/jpeg"))).GetProperty("LastName").GetString());
        Assert.Equal("10000000146", Body(await Create().OcrTc(File("application/pdf"))).GetProperty("tcNumber").GetString());
        Assert.Equal(2, ocr.Calls);

        // Toplu ekleme: her satır pasaport olarak servisten geçer; hatalar ad ile döner; sınır ve bozuk veri.
        var json = JsonSerializer.Serialize(new[]
        {
            new { FirstName = "John", LastName = "Smith", DocumentNumber = "123456789", CountryCode = "X", BirthDate = "1985-01-01" },
            new { FirstName = "Bad", LastName = "Row", DocumentNumber = "1", CountryCode = "X", BirthDate = "1985-01-01" }
        });
        var batch = Body(await Create().AddGuestsBatch(7, json));
        Assert.Equal((1, 1), (batch.GetProperty("added").GetInt32(), batch.GetProperty("failed").GetInt32()));
        Assert.Equal("Bad Row: kısa", batch.GetProperty("errors")[0].GetString());
        Assert.All(guests.Added, g => Assert.Equal((7, Core.Enums.GuestDocumentType.Passport), (g.ReservationId, g.DocumentType)));
        Assert.Equal("Veri okunamadı.", Body(await Create().AddGuestsBatch(7, "{bozuk")).GetProperty("errors")[0].GetString());
        var tooMany = JsonSerializer.Serialize(Enumerable.Range(0, ReservationManagementController.BatchMaxGuests + 1).Select(_ => new { FirstName = "A" }));
        Assert.StartsWith("Tek seferde en çok", Body(await Create().AddGuestsBatch(7, tooMany)).GetProperty("errors")[0].GetString());
        Assert.Equal(2, guests.Added.Count);
    }

    private sealed class FakeOcr : IPassportOcrService
    {
        public bool Configured { get; set; } = true;
        public int Calls { get; private set; }
        public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default) => Task.FromResult(Configured);

        public Task<PassportOcrResultDto> ExtractAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new PassportOcrResultDto { Success = true, LastName = "Smith" });
        }

        public Task<(bool Ok, string? TcNumber, string? Error)> ExtractTcNumberAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult((true, (string?)"10000000146", (string?)null));
        }
    }

    private sealed class FakeModules : IModuleService
    {
        public bool On { get; set; }
        public Task<bool> IsEnabledAsync(string moduleKeyOrSettingKey) => Task.FromResult(On && moduleKeyOrSettingKey == ModuleKeys.PassportOcr);
        public Task<Dictionary<string, bool>> GetModuleStatesAsync() => Task.FromResult(new Dictionary<string, bool>());
    }

    private sealed class FakeGuests : IReservationGuestService
    {
        public List<ReservationGuestInputDto> Added { get; } = [];
        public Task<(bool Success, string? Error)> AddAsync(ReservationGuestInputDto dto)
        {
            Added.Add(dto);
            return Task.FromResult(dto.DocumentNumber.Length > 3 ? (true, (string?)null) : (false, (string?)"kısa"));
        }
        public Task<IReadOnlyList<ReservationGuestDto>> GetByReservationAsync(int reservationId) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> UpdateAsync(int guestId, ReservationGuestInputDto dto) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> DeleteAsync(int guestId) => throw new NotSupportedException();
        public Task<List<ReservationListDto>> GetDailyAsync(DateTime day) => throw new NotSupportedException();
        public Task<Dictionary<int, (Core.Enums.GuestDocumentType Type, string Number)>> GetIdentityNumbersAsync(IReadOnlyCollection<int> reservationIds) => throw new NotSupportedException();
    }
}

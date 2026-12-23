extern alias WebHost;

using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;
using ToastMessages = WebHost::IVA.HotelManagement.Web.Infrastructure.ToastMessages;

namespace IVA.HotelManagement.Tests;

// İşlem sonucu bildirimleri (13.11.2026): platform konsolu, otel paneli ve kurulum sihirbazında her işlem sonucu yalnız
// kısa bildirimdir (toast). Düzen sayfası TempData mesajlarını bir kez toplayıp gizli veri bloğu olarak basar
// (Views/Shared/_Toasts.cshtml); wwwroot/js/toast.js gösterir. Bu testler toplama kurallarını doğrular; HTTP testleri
// (AdminPartialSubmitHttpTests, PlatformPartialSubmitHttpTests) bloğun sayfada bir kez çıktığını ve tüketildiğini.
public sealed class ToastNotificationTests
{
    [Fact]
    public void EveryResultKeyBecomesAToastOfItsKind()
    {
        var (tempData, viewData) = Dictionaries();
        tempData["SuccessMessage"] = "Kaydedildi.";
        tempData["Error"] = "Silinemedi.";
        tempData["WarningMessage"] = "Kısmen tamamlandı.";
        tempData["PlatformMessage"] = "Otel etkinleştirildi.";
        tempData["ChannexError"] = "Channex yanıt vermedi.";
        tempData["SetupError"] = "Lütfen bir dosya seçin.";
        tempData["KeptRooms"] = "Korunan odalar: 101";
        tempData["ThemeDraft"] = "{}"; // mesaj değil, bildirime gitmez

        var toasts = ToastMessages.Collect(tempData, viewData);

        Assert.Contains(new ToastMessages.Item("success", "Kaydedildi."), toasts);
        Assert.Contains(new ToastMessages.Item("error", "Silinemedi."), toasts);
        Assert.Contains(new ToastMessages.Item("warning", "Kısmen tamamlandı."), toasts);
        Assert.Contains(new ToastMessages.Item("success", "Otel etkinleştirildi."), toasts);
        Assert.Contains(new ToastMessages.Item("error", "Channex yanıt vermedi."), toasts);
        Assert.Contains(new ToastMessages.Item("error", "Lütfen bir dosya seçin."), toasts);
        Assert.Contains(new ToastMessages.Item("warning", "Korunan odalar: 101"), toasts);
        Assert.Equal(7, toasts.Count);
    }

    [Fact]
    public void PageResultsAreAddedOnceAndBlankTextIsIgnored()
    {
        var (tempData, viewData) = Dictionaries();
        tempData["PlatformError"] = "Otel adı boş olamaz.";
        // Detail sayfası bölüm hatasını (Model.ErrorMessage) ekler; aynı metin TempData'da da olsa bir kez gösterilir.
        ToastMessages.Add(viewData, "danger", "Otel adı boş olamaz.");
        ToastMessages.Add(viewData, ToastMessages.Info, "  ");
        ToastMessages.Add(viewData, ToastMessages.Success, null);
        ToastMessages.Add(viewData, "warn", " Dikkat ");

        var toasts = ToastMessages.Collect(tempData, viewData);

        Assert.Equal([new("error", "Otel adı boş olamaz."), new("warning", "Dikkat")], toasts);
    }

    [Fact]
    public void PageStateErrorStaysWhileTheActionResultGoesToTheToast()
    {
        Assert.Null(ToastMessages.Remainder(null, "x"));
        Assert.Null(ToastMessages.Remainder("Channex yanıt vermedi.", "Channex yanıt vermedi."));
        Assert.Equal("Kayıtlı bilgiler okunamadı.", ToastMessages.Remainder("Kayıtlı bilgiler okunamadı.", "Channex yanıt vermedi."));
        Assert.Equal("Kayıtlı bilgiler okunamadı.", ToastMessages.Remainder("Kayıtlı bilgiler okunamadı.", null));
        Assert.Equal("Uzak oda tipi durumu doğrulanamadı: x",
            ToastMessages.Remainder("Kaydedilemedi. Uzak oda tipi durumu doğrulanamadı: x", "Kaydedilemedi."));
    }

    [Fact]
    public void ToastBlockIsReadAsPlainTextFromTheRenderedPage()
    {
        const string html = "<main></main><div id=\"toast-data\" data-toast-data hidden>\n" +
            "<p data-toast-type=\"success\">&quot;Bah&#xE7;e&quot; pasife al&#x131;nd&#x131;.</p>\n" +
            "<p data-toast-type=\"error\">&lt;script&gt;x&lt;/script&gt;</p>\n</div>";
        Assert.Equal([("success", "\"Bahçe\" pasife alındı."), ("error", "<script>x</script>")], Toasts(html));
    }

    // Sayfadaki bildirim bloğu: tam olarak bir tane olmalı; içindeki (tür, metin) çiftleri döner.
    internal static List<(string Type, string Text)> Toasts(string html)
    {
        var blocks = Regex.Matches(html, "<div id=\"toast-data\" data-toast-data hidden>(.*?)</div>", RegexOptions.Singleline);
        Assert.Single(blocks);
        return Regex.Matches(blocks[0].Groups[1].Value, "<p data-toast-type=\"([a-z]+)\">(.*?)</p>", RegexOptions.Singleline)
            .Select(m => (m.Groups[1].Value, WebUtility.HtmlDecode(m.Groups[2].Value).Trim()))
            .ToList();
    }

    private static (TempDataDictionary, ViewDataDictionary) Dictionaries() =>
        (new TempDataDictionary(new DefaultHttpContext(), new MemoryTempDataProvider()),
         new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary()));

    private sealed class MemoryTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}

using IVA.HotelManagement.Web.Controllers.Admin;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026: Yeni Rezervasyon ve Düzenle formları ters tarihi aynı betikle (wwwroot/js/stay-dates.js) Çıkış Tarihi
// alanının altında anında yazar. Kaynak denetimleri her ortamda çalışır; davranış testi Node ile ayrıca çalıştırılır:
//     node --test IVA.HotelManagement.Tests/js/stay-dates.test.js
public sealed class ReservationStayDatesScriptTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));

    [Fact]
    public void SharedScriptUsesTheServerMessage()
    {
        Assert.Contains($"'{ReservationManagementController.CheckOutBeforeCheckInMessage}'", Read("wwwroot", "js", "stay-dates.js"));
        // Yeni Rezervasyon metni ve kuralı kopyalamaz, ortak betiği kullanır.
        var create = Read("wwwroot", "js", "reservation-create.js");
        Assert.Contains("StayDates.bind(checkIn, checkOut, byId('checkOutError'), calculatePrice)", create);
        Assert.DoesNotContain(ReservationManagementController.CheckOutBeforeCheckInMessage, create);
    }

    [Theory]
    [InlineData("Create.cshtml", "<script src=\"~/js/reservation-create.js\"")]
    [InlineData("Edit.cshtml", "StayDates.bind(document.getElementById('CheckInDate'), document.getElementById('CheckOutDate'), document.getElementById('checkOutError'))")]
    public void BothReservationFormsLoadTheSharedScriptBeforeUsingIt(string view, string user)
    {
        var html = Read("Views", "Admin", "Reservations", view);
        var shared = html.IndexOf("<script src=\"~/js/stay-dates.js\" asp-append-version=\"true\"></script>", StringComparison.Ordinal);
        var use = html.IndexOf(user, StringComparison.Ordinal);
        Assert.True(shared > 0 && use > shared, $"{view}: stay-dates.js kullanılmadan önce yüklenmeli.");
        Assert.Contains("id=\"checkOutError\"", html);
    }
}

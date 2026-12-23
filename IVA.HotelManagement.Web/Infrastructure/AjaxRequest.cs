namespace IVA.HotelManagement.Web.Infrastructure;

// Eski AJAX dalları (JSON ya da liste parçası dönen) ile kısmi form gönderimini (wwwroot/js/partial-submit.js) ayırır.
// Kısmi gönderim de X-Requested-With taşır (oturum düşünce yönlendirme yerine 401 alınsın diye) ama tam sayfa HTML
// bekler; X-Partial-Submit başlığı onu normal form gönderimi yapar. fetch yönlendirmeyi izlerken başlıklar korunur,
// bu yüzden yönlendirilen GET de normal sayfa döner.
public static class AjaxRequest
{
    public const string PartialSubmitHeader = "X-Partial-Submit";

    public static bool IsLegacyAjax(HttpRequest request) =>
        string.Equals(request.Headers.XRequestedWith, "XMLHttpRequest", StringComparison.Ordinal)
        && !request.Headers.ContainsKey(PartialSubmitHeader);
}

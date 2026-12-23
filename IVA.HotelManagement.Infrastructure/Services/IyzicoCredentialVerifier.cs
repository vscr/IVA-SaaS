using Iyzipay;
using Iyzipay.Model;
using Iyzipay.Request;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Infrastructure.Services;

// İmzalı ama para hareketi yaratmayan BIN sorgusu. Yalnız kimlik hatası anahtarı reddeder: başka bir yanıt da
// iyzico'nun imzayı kabul ettiğini gösterir.
public sealed class IyzicoCredentialVerifier : IIyzicoCredentialVerifier
{
    private const string SampleBin = "589004";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly HashSet<string> CredentialErrors = ["1000", "1001"];

    public async Task<string?> CheckAsync(IyzicoSettings settings, CancellationToken ct = default)
    {
        var options = new Options { ApiKey = settings.ApiKey, SecretKey = settings.SecretKey, BaseUrl = settings.BaseUrl };
        var request = new RetrieveBinNumberRequest { Locale = Locale.TR.ToString(), BinNumber = SampleBin };
        try
        {
            var response = await Task.Run(() => BinNumber.Retrieve(request, options), ct).WaitAsync(Timeout, ct);
            return CredentialErrors.Contains(response.ErrorCode ?? "")
                ? "iyzico bu anahtarları kabul etmedi. Anahtarları ve seçili ortamı kontrol edin."
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return "iyzico'ya ulaşılamadı; anahtarlar doğrulanamadığı için kaydedilmedi. Yeniden deneyin.";
        }
    }
}

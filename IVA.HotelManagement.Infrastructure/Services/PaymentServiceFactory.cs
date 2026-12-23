using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Otelin online ödeme sağlayıcısını kurar (Sanal POS tasarımı §3). Yeni ödeme otelin seçtiği sağlayıcıyla açılır
/// (<c>payment_provider</c>; yoksa dağıtım ayarı, o da yoksa iyzico). Var olan ödemenin dönüşü, mutabakatı ve iadesi her zaman
/// ödemenin alındığı hesapla yapılır: parmak izinin öneki sağlayıcıyı, arşiv hesabı verir. Sağlayıcı değişse de eski ödeme
/// yeni hesaba sorulmaz.
/// </summary>
public class PaymentServiceFactory : IPaymentServiceFactory
{
    private readonly IServiceProvider _serviceProvider;
    private readonly PaymentSettings _settings;

    public PaymentServiceFactory(IServiceProvider serviceProvider, IOptions<PaymentSettings> settings)
    {
        _serviceProvider = serviceProvider;
        _settings = settings.Value;
    }

    /// <summary>Otelin yeni ödemeler için seçtiği sağlayıcı (ayar değeri, küçük harf).</summary>
    public string SelectedProvider =>
        PaymentProviders.Normalize(_serviceProvider.GetService<IPaymentProviderSelection>()?.ReadSelectedProvider()
            ?? PaymentProviders.FromName(_settings.ActiveProvider) ?? _settings.ActiveProvider);

    public IPaymentService GetActiveProvider() => SelectedProvider switch
    {
        PaymentProviders.Iyzico => _serviceProvider.GetRequiredService<IyzicoPaymentService>(),
        PaymentProviders.NestPay => _serviceProvider.GetRequiredService<NestPayPaymentService>(),
        var other => throw new NotSupportedException($"Ödeme sağlayıcısı desteklenmiyor: {other}")
    };

    public IPaymentService GetProviderFor(string? accountRef)
    {
        if (accountRef == null) return GetActiveProvider();
        var provider = PaymentProviders.FromAccountRef(accountRef);
        if (provider == PaymentProviders.Iyzico)
        {
            // Otelin şu anki iyzico hesabı (seçili sağlayıcı başka olsa da), sonra arşiv. Arşivde yoksa boş hesap: sağlayıcıya
            // gitmeden "bilgiler bulunamadı" hatası döner, yanlış hesaba sorulmaz.
            var current = _serviceProvider.GetRequiredService<IyzicoPaymentService>();
            if (current.AccountRef == accountRef) return current;
            var archived = _serviceProvider.GetService<IPaymentCredentialArchive>()?.ReadArchived<IyzicoSettings>(provider, accountRef);
            return new IyzicoPaymentService(Options.Create(archived ?? new IyzicoSettings()));
        }
        if (provider == PaymentProviders.NestPay)
        {
            var current = _serviceProvider.GetRequiredService<NestPayPaymentService>();
            if (current.AccountRef == accountRef) return current;
            var archived = _serviceProvider.GetService<IPaymentCredentialArchive>()?.ReadArchived<NestPaySettings>(provider, accountRef);
            return new NestPayPaymentService(Options.Create(archived ?? new NestPaySettings()),
                _serviceProvider.GetRequiredService<NestPayBankCatalog>(), _serviceProvider.GetRequiredService<INestPayStatusQuery>());
        }
        return new UnavailablePaymentService(PaymentProviders.Name(provider), accountRef);
    }
}

/// <summary>Bu sunucuda henüz kurulamayan sağlayıcının hesabı: hiçbir işlem sağlayıcıya gitmez, hepsi hatayla döner.</summary>
public sealed class UnavailablePaymentService(string providerName, string? accountRef) : IPaymentService
{
    private const string Message = "Bu ödemenin sağlayıcısı bu sürümde desteklenmiyor; işlemi sağlayıcının panelinden yapın.";

    public string ProviderName => providerName;
    public bool IsConfigured => false;
    public string? AccountRef => accountRef;

    public Task<Core.DTOs.PaymentInitResultDto> InitializeAsync(Core.DTOs.PaymentRequestDto request) =>
        Task.FromResult(new Core.DTOs.PaymentInitResultDto { ErrorMessage = Message });

    public Task<Core.DTOs.PaymentResultDto> VerifyAsync(string token) =>
        Task.FromResult(new Core.DTOs.PaymentResultDto { ErrorMessage = Message });

    public Task<Core.DTOs.PaymentRefundResultDto> RefundAsync(Core.DTOs.PaymentRefundRequestDto request) =>
        Task.FromResult(new Core.DTOs.PaymentRefundResultDto { ErrorMessage = Message });

    public Task<Core.DTOs.PaymentRefundResultDto> CancelAsync(Core.DTOs.PaymentRefundRequestDto request) =>
        Task.FromResult(new Core.DTOs.PaymentRefundResultDto { ErrorMessage = Message });
}

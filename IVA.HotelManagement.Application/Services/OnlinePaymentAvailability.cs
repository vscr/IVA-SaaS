using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Application.Services;

public class OnlinePaymentAvailability : IOnlinePaymentAvailability
{
    private readonly IModuleService _modules;
    private readonly IPaymentServiceFactory _paymentFactory;

    public OnlinePaymentAvailability(IModuleService modules, IPaymentServiceFactory paymentFactory)
    {
        _modules = modules;
        _paymentFactory = paymentFactory;
    }

    public async Task<bool> IsAvailableAsync()
    {
        // Yetkisiz otelde sağlayıcı ayarı hiç okunmaz; desteklenmeyen sağlayıcı sayfayı düşürmez, ödeme kapalı sayılır.
        if (!await _modules.IsEnabledAsync(ModuleKeys.OnlinePayment)) return false;
        try { return _paymentFactory.GetActiveProvider().IsConfigured; }
        catch (NotSupportedException) { return false; }
    }
}

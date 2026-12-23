namespace IVA.HotelManagement.Core.Interfaces;

public interface IPaymentServiceFactory
{
    IPaymentService GetActiveProvider();
    /// <summary>Mevcut ödemenin işlemleri (dönüş, mutabakat, iade) için ödemenin alındığı hesap.</summary>
    IPaymentService GetProviderFor(string? accountRef) => GetActiveProvider();
}

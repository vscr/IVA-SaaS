namespace IVA.HotelManagement.Core.Enums;

/// <summary>Heritage tahsilat defteri satırının türü. Tutarın işareti türden bağımsız: tahsilat artı, iade/geri al eksi.</summary>
public enum PaymentEntryKind
{
    /// <summary>Tahsilat (panelden elle ya da online kart ödemesi).</summary>
    Collection = 0,

    /// <summary>Kart iadesi (sağlayıcı üzerinden).</summary>
    Refund = 1,

    /// <summary>Elle girilmiş bir tahsilatın geri alınması (silme yerine eksi satır).</summary>
    Reversal = 2,

    /// <summary>Defterden önceki kayıt: AddTenantPaymentLedger taşımasında rezervasyonun o anki ödenen tutarı.</summary>
    Opening = 3
}

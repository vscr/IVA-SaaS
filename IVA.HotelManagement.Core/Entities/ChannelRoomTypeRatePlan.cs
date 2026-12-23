using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// OTA'da satılan bir IVA fiyat planının (<see cref="RatePlan.SellOnChannels"/>) bir Channex oda tipindeki karşılığı:
/// oda tipi başına plan başına bir Channex rate plan (sell_mode=per_person, rate_mode=manual, TRY). Standart plan burada
/// değil, <see cref="ChannelRoomType.ExternalRatePlanId"/> üzerindedir. Satır plan pasife alınsa, işareti kaldırılsa ya da
/// silinse de korunur: uzak plan silinmez, ARI ile bütün takvimde <c>stop_sell=true</c> gönderilir.
/// <see cref="RatePlanId"/> bilerek yabancı anahtar değildir; silinen plan "pasif" gibi işlenir ve uzak kimlik kaybolmaz.
/// Oluşturma kanıtı (<see cref="CreatePending"/>, baseline, imza) Standart planınkiyle aynı kuraldır: belirsiz POST
/// sonucu hiçbir zaman körlemesine tekrarlanmaz.
/// </summary>
public class ChannelRoomTypeRatePlan : BaseEntity
{
    public int ChannelRoomTypeId { get; set; }
    public ChannelRoomType ChannelRoomType { get; set; } = null!;

    /// <summary>IVA <see cref="RatePlan"/> kimliği (tenant kapsamlı, yabancı anahtarsız).</summary>
    public int RatePlanId { get; set; }

    [MaxLength(100)]
    public string? ExternalRatePlanId { get; set; }

    /// <summary>Channex'e en son yazılan/doğrulanan başlık.</summary>
    [MaxLength(255)]
    public string? Title { get; set; }

    /// <summary>Channex'e en son yazılan/doğrulanan <c>meal_type</c>.</summary>
    [MaxLength(40)]
    public string? MealType { get; set; }

    public bool CreatePending { get; set; }
    public string? CreateBaselineJson { get; set; }
    [MaxLength(400)]
    public string? CreateSignature { get; set; }
}

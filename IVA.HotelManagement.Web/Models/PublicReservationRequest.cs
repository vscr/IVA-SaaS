using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// The only shape an anonymous visitor can post to the public booking wizard (Heritage <c>GuestReservationForm</c>). Price,
/// source, admin override, group id, terms acceptance time and extra-service prices are not bindable here; the server
/// derives them. Admin privileges exist only on <see cref="ReservationCreateDto"/> instances built by authorized server flows.
/// </summary>
public sealed class PublicReservationRequest
{
    public int RoomId { get; set; }

    public List<int> AdditionalRoomIds { get; set; } = new();

    [DataType(DataType.Date)]
    public DateTime CheckInDate { get; set; }

    [DataType(DataType.Date)]
    public DateTime CheckOutDate { get; set; }

    [MaxLength(150)]
    public string? GuestName { get; set; }

    public string? GuestPhone { get; set; }

    public string? GuestEmail { get; set; }

    [MaxLength(30)]
    public string? PassportNumber { get; set; }

    /// <summary>Kimlik türü: "TurkishIdentity" ya da "Passport" (Heritage <c>GuestIdentity</c>); boşsa numaradan çıkarılır.</summary>
    public string? IdentityType { get; set; }

    public int GuestCount { get; set; } = 1;

    [Range(0, 12)]
    public int ChildCount { get; set; }

    public List<int>? ChildAges { get; set; }

    /// <summary>Seçilen fiyat planı (Heritage); boş/0 = Standart. Sunucu aktif planı ve fiyatını kendisi çözer.</summary>
    public int? RatePlanId { get; set; }

    public string PaymentMethod { get; set; } = PaymentMethods.BankTransfer;

    [MaxLength(1000)]
    public string? Notes { get; set; }

    /// <summary>Misafir yasal metinleri onayladı mı (onay anı sunucuda yazılır).</summary>
    public bool AcceptTerms { get; set; }

    /// <summary>Formda gösterilen koşul sürümü; kayıtta güncel sürümle karşılaştırılır.</summary>
    [MaxLength(40)]
    public string? TermsVersion { get; set; }

    /// <summary>Misafirin gördüğü toplam (fiyat dökümünden); kayıttaki tutar farklıysa yeniden onay istenir.</summary>
    public decimal? ExpectedTotal { get; set; }

    /// <summary>Gönderim kimliği: aynı kimlikle tekrar gönderimde ilk kaydın sonucu döner, ikinci rezervasyon açılmaz.</summary>
    [MaxLength(64)]
    public string? ClientRequestId { get; set; }

    // The wizard posts SelectedExtraServices[i].ExtraServiceId + .RoomId; a dictionary binds every selection whatever the
    // keys are. Only ids are read; posted price fields are ignored. RoomId empty = main room.
    public Dictionary<string, PublicExtraServiceSelection> SelectedExtraServices { get; set; } = new();

    /// <summary>
    /// Misafirin oda oda seçimi (serbest çoklu oda): kişi dağılımı ve oda başına fiyat planı. Boşsa kişiler sunucuda
    /// dağıtılır ve <see cref="RatePlanId"/> bütün odalara uygulanır. Fiyat gönderilmez; sunucu hesaplar.
    /// </summary>
    public Dictionary<string, PublicRoomSelection> RoomSelections { get; set; } = new();

    /// <summary>Seçilen odaya ait ek hizmetler (yinelenen yok).</summary>
    public List<SelectedExtraServiceDto> ExtrasFor(int roomId) =>
        (SelectedExtraServices?.Values ?? Enumerable.Empty<PublicExtraServiceSelection>())
            .Where(s => s != null && s.ExtraServiceId > 0 && (s.RoomId ?? RoomId) == roomId)
            .Select(s => s.ExtraServiceId)
            .Distinct()
            .Select(id => new SelectedExtraServiceDto { ExtraServiceId = id })
            .ToList();

    /// <summary>Seçimlerin hepsi formdaki odalardan birine ait mi.</summary>
    public bool ExtrasBelongToRooms(IReadOnlyCollection<int> roomIds) =>
        (SelectedExtraServices?.Values ?? Enumerable.Empty<PublicExtraServiceSelection>())
            .Where(s => s != null && s.ExtraServiceId > 0)
            .All(s => roomIds.Contains(s.RoomId ?? RoomId));

    public ReservationCreateDto ToCreateDto() => new()
    {
        RoomId = RoomId,
        AdditionalRoomIds = AdditionalRoomIds?.Where(id => id > 0).ToList() ?? new(),
        CheckInDate = CheckInDate.Date,
        CheckOutDate = CheckOutDate.Date,
        GuestName = GuestName?.Trim() ?? string.Empty,
        GuestPhone = GuestPhone?.Trim(),
        GuestEmail = string.IsNullOrWhiteSpace(GuestEmail) ? null : GuestEmail.Trim(),
        PassportNumber = string.IsNullOrWhiteSpace(PassportNumber) ? null : PassportNumber.Trim(),
        GuestCount = GuestCount,
        ChildCount = ChildCount,
        ChildAges = ChildAges,
        PaymentMethod = PaymentMethod,
        RatePlanId = RatePlanId is > 0 ? RatePlanId : null,
        Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim(),
        Source = ReservationSources.Direct,
        IsAdminOverride = false,
        TotalPriceOverride = null,
        ExternalId = null,
        TermsAcceptedAt = null,
        TermsVersion = null,
        TermsLanguage = null,
        SelectedExtraServices = ExtrasFor(RoomId)
    };
}

public sealed class PublicRoomSelection
{
    public int RoomId { get; set; }

    public int GuestCount { get; set; }

    public int ChildCount { get; set; }

    /// <summary>Bu odanın fiyat planı; boş/0 = Standart.</summary>
    public int? RatePlanId { get; set; }
}

public sealed class PublicExtraServiceSelection
{
    public int ExtraServiceId { get; set; }

    /// <summary>Hizmetin seçildiği oda (çok odalı seçimde); boşsa ana oda.</summary>
    public int? RoomId { get; set; }
}

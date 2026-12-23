using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Web.Models.Setup;

// İlk kurulum sihirbazı adım modelleri (docs/SETUP_WIZARD_REDESIGN.md). Her adım kendi formunu ayrı kaydeder.

/// <summary>Sihirbaz sayfalarının ortak üst bilgisi (ilerleme çubuğu, paket rozeti).</summary>
public sealed class SetupChrome
{
    public static readonly IReadOnlyList<string> StepTitles =
    [
        "İşletme bilgileri", "Oda tipleri ve odalar", "Fiyatlar", "Kurallar, vergi, iptal", "Ödeme yöntemleri",
        "Diller ve içerik", "Görseller", "Yasal bilgiler", "Özet ve yayın"
    ];

    public int Step { get; init; }
    public IReadOnlyCollection<int> Done { get; init; } = [];
    public int CurrentStep { get; init; }
    public string HotelName { get; init; } = "";
    public string PackageName { get; init; } = "";
    public bool Skippable { get; init; }
    public string Title => Step is >= 1 and <= 9 ? StepTitles[Step - 1] : "Yönetici hesabı";
}

/// <summary>0 — Tek kiracılı modda ilk yönetici hesabı (çok kiracılı modda hesap platformda açılır).</summary>
public class SetupAccountModel
{
    [Required(ErrorMessage = "Ad soyad zorunludur.")]
    [MaxLength(100)]
    [Display(Name = "Yönetici Ad Soyad")]
    public string AdminFullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Yönetici e-posta adresi zorunludur.")]
    [EmailAddress(ErrorMessage = "Geçerli bir e-posta adresi girin.")]
    [Display(Name = "Yönetici E-posta")]
    public string AdminEmail { get; set; } = string.Empty;

    [Required(ErrorMessage = "Şifre zorunludur.")]
    [MinLength(Security.PasswordPolicy.MinimumLength, ErrorMessage = Security.PasswordPolicy.LengthError)]
    [DataType(DataType.Password)]
    [Display(Name = "Şifre")]
    public string AdminPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Şifre tekrarı zorunludur.")]
    [DataType(DataType.Password)]
    [Compare(nameof(AdminPassword), ErrorMessage = "Şifreler eşleşmiyor.")]
    [Display(Name = "Şifre Tekrar")]
    public string AdminPasswordConfirm { get; set; } = string.Empty;
}

/// <summary>1 — İşletme bilgileri.</summary>
public class SetupBusinessModel
{
    [Required(ErrorMessage = "İşletme adı zorunludur.")]
    [MaxLength(150)]
    [Display(Name = "İşletme adı")]
    public string BusinessName { get; set; } = string.Empty;

    [Required(ErrorMessage = "İşletme türü zorunludur.")]
    [Display(Name = "İşletme türü")]
    public string BusinessType { get; set; } = Core.Constants.BusinessTypes.Default;

    [MaxLength(50)]
    [Display(Name = "Telefon")]
    public string? ContactPhone { get; set; }

    [EmailAddress(ErrorMessage = "Geçerli bir e-posta adresi girin.")]
    [MaxLength(150)]
    [Display(Name = "İletişim e-postası")]
    public string? ContactEmail { get; set; }

    [MaxLength(30)]
    [Display(Name = "WhatsApp numarası")]
    public string? WhatsappNumber { get; set; }

    [MaxLength(300)]
    [Display(Name = "Instagram adresi")]
    public string? InstagramUrl { get; set; }

    [Required(ErrorMessage = "Adres zorunludur.")]
    [MaxLength(500)]
    [Display(Name = "Adres")]
    public string? ContactAddress { get; set; }

    [MaxLength(4000)]
    [Display(Name = "Harita bağlantısı")]
    public string? MapUrl { get; set; }

    /// <summary>Yalnız gösterim: platformun belirlediği saat dilimi.</summary>
    public string TimeZoneId { get; set; } = "Europe/Istanbul";
}

/// <summary>
/// 2 — Oda tipleri ve odalar. İki giriş biçimi: "her birim ayrı" (<see cref="Units"/>: birim başına bir oda tipi ve
/// bir oda, tip adı birim adıdır) ya da "oda tipi kullan" (<see cref="Types"/>: bir tipten birden çok oda). Sayfa iki
/// bölümü de taşır; yalnız <see cref="Mode"/> ile seçilen bölüm kaydedilir.
/// </summary>
public class SetupRoomTypesModel
{
    /// <summary><c>units</c> ya da <c>types</c>; boş gelirse <c>types</c> (eski form).</summary>
    public string? Mode { get; set; }

    public List<SetupRoomTypeInput> Types { get; set; } = new();
    public List<SetupUnitInput> Units { get; set; } = new();

    /// <summary>"N birim oluştur" kısayolu: listeyi bu sayıya tamamlar (birim silmez).</summary>
    public int? UnitTarget { get; set; }

    public bool IsUnits => Mode == Core.Helpers.SetupWizardState.UnitsMode;

    /// <summary>Yalnız gösterim: kısayol sonrası kısa bilgi.</summary>
    public string? Notice { get; set; }

    /// <summary>Yalnız gösterim: kısayolla eklenen ilk birimin sırası (imleç oraya gider).</summary>
    public int? FocusUnit { get; set; }
}

/// <summary>"Her birim ayrı" satırı: bir birim = bir oda tipi + bir oda.</summary>
public class SetupUnitInput
{
    /// <summary>Birimin oda tipi (0: yeni).</summary>
    public int Id { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public int Adults { get; set; } = 2;
    public int Children { get; set; }
    public decimal? Price { get; set; }
    public bool Remove { get; set; }

    /// <summary>Yalnız gösterim: tipteki oda sayısı (oda tipi girişinden gelen çok odalı tip).</summary>
    public int RoomCount { get; set; }
}

public class SetupRoomTypeInput
{
    public int Id { get; set; }

    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public int Count { get; set; } = 1;
    public string? CodePrefix { get; set; }
    public int FirstNumber { get; set; } = 1;
    public int BaseGuestCount { get; set; } = 2;
    public int Capacity { get; set; } = 2;
    public int MaxChildren { get; set; }

    [MaxLength(200)]
    public string? BedLayout { get; set; }

    public int? AreaSqm { get; set; }

    [MaxLength(200)]
    public string? ViewDescription { get; set; }

    public bool PriceIncludesBreakfast { get; set; }

    [MaxLength(2000)]
    public string? Description { get; set; }

    public bool Remove { get; set; }
    public List<SetupRoomInput> Rooms { get; set; } = new();
}

public class SetupRoomInput
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

/// <summary>3 — Fiyatlar.</summary>
public class SetupPricesModel
{
    public List<SetupPriceInput> Types { get; set; } = new();

    public bool AddSeason { get; set; }
    [MaxLength(100)] public string? SeasonName { get; set; }
    public DateTime? SeasonStart { get; set; }
    public DateTime? SeasonEnd { get; set; }

    public bool AddNonRefundablePlan { get; set; }
    public decimal NonRefundableDiscountPercent { get; set; } = 10;
}

public class SetupPriceInput
{
    public int RoomTypeId { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal BasePrice { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public decimal? SeasonPrice { get; set; }
}

/// <summary>4 — Kurallar, vergi, iptal ve ön ödeme.</summary>
public class SetupRulesModel
{
    public string CheckInTime { get; set; } = "15:00";
    public string CheckOutTime { get; set; } = "11:00";
    public string? PetsPolicy { get; set; }
    public string? SmokingPolicy { get; set; }

    public string? VatRate { get; set; } = "10";
    public string? AccommodationRate { get; set; } = "2";
    public bool TaxBreakdownEnabled { get; set; }
    public bool RatesConfirmed { get; set; }

    public bool IdentityRequired { get; set; }

    public int FreeCancellationDays { get; set; } = Core.Helpers.CancellationPolicyResolver.DefaultFreeCancellationDays;
    public int PrepaymentNights { get; set; } = Core.Helpers.CancellationPolicyResolver.DefaultPrepaymentNights;
    public int NoShowMaxNights { get; set; } = Core.Helpers.CancellationPolicyResolver.DefaultNoShowMaxNights;

    [MaxLength(1000)]
    public string? CancellationNote { get; set; }

    /// <summary>Yalnız gösterim: çocuk yaş bantları.</summary>
    public List<string> ChildBands { get; set; } = new();
}

/// <summary>5 — Ödeme yöntemleri ve süre aşımları.</summary>
public class SetupPaymentModel
{
    [MaxLength(100)] public string? BankName { get; set; }
    [MaxLength(100)] public string? BankAccountHolder { get; set; }
    [MaxLength(50)] public string? BankIban { get; set; }
    public bool PayAtHotelEnabled { get; set; }

    [MaxLength(100)] public string? WesternUnionReceiverName { get; set; }
    [MaxLength(100)] public string? WesternUnionReceiverCountry { get; set; }

    public int CreditCardMinutes { get; set; } = 30;
    public int BankTransferHours { get; set; } = 2;
    public int WesternUnionHours { get; set; } = 6;

    public bool ExchangeRatesEnabled { get; set; }

    /// <summary>Yalnız gösterim: pakete göre online ödeme durumu.</summary>
    public bool OnlinePaymentGranted { get; set; }
    public bool OnlinePaymentReady { get; set; }
    public bool IsPremium { get; set; }
}

/// <summary>6 — Diller ve içerik.</summary>
public class SetupContentModel
{
    public List<SetupLanguageInput> Languages { get; set; } = new();

    [MaxLength(200)] public string? Tagline { get; set; }
    [MaxLength(500)] public string? FooterText { get; set; }
    [MaxLength(300)] public string? MetaDescription { get; set; }
}

public class SetupLanguageInput
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public List<SetupTypeNameInput> TypeNames { get; set; } = new();
}

public class SetupTypeNameInput
{
    public int RoomTypeId { get; set; }
    public string TurkishName { get; set; } = string.Empty;
    [MaxLength(100)] public string? Name { get; set; }
    [MaxLength(2000)] public string? Description { get; set; }
}

/// <summary>7 — Görseller (yüklemeler ayrı isteklerle yapılır; bu form yalnız temayı ve renkleri kaydeder).</summary>
public class SetupImagesModel
{
    /// <summary>Misafir sitesi teması (ThemeCatalog); seçilen temanın bütün değerleri yazılır.</summary>
    public string ThemeId { get; set; } = IVA.HotelManagement.Core.Helpers.ThemeCatalog.DefaultId;
    /// <summary>Renk takımı (docs/THEME_PALETTES.md); gelmezse ya da boşsa temanın varsayılan takımı.</summary>
    public string? ThemePaletteId { get; set; }
    public string ThemeColorPrimary { get; set; } = "#7C5C3E";
    public string ThemeColorAccent { get; set; } = "#C9A96E";

    public string? LogoUrl { get; set; }
    public string? FaviconUrl { get; set; }
    public List<string> HeroSlides { get; set; } = new();
    public List<SetupTypePhotos> TypePhotos { get; set; } = new();
}

public class SetupTypePhotos
{
    public int RoomTypeId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int PhotoCount { get; set; }
    public string? CoverPath { get; set; }
}

/// <summary>8 — Yasal bilgiler.</summary>
public class SetupLegalModel
{
    [MaxLength(250)] public string? CompanyTitle { get; set; }
    [MaxLength(30)] public string? Mersis { get; set; }
    [MaxLength(150)] public string? Kep { get; set; }
    [MaxLength(200)] public string? TradeRegistry { get; set; }
    public string? LegalPreview { get; set; }
}

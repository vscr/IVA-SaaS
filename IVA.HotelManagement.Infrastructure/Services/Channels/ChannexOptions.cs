namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>The only Channex API hosts IVA talks to; there is no free-form URL setting.</summary>
public enum ChannexEnvironment
{
    Staging = 0,
    Production = 1
}

public sealed class ChannexOptions
{
    public bool Enabled { get; set; }
    public string ApiKey { get; set; } = "";
    public string PropertyId { get; set; } = "";
    /// <summary>Staging unless explicitly switched; the API key, property and remote ids belong to one environment.</summary>
    public ChannexEnvironment Environment { get; set; } = ChannexEnvironment.Staging;
    public string TimeZoneId { get; set; } = "Europe/Istanbul";
    public int HorizonDays { get; set; } = 90;
    public string WebhookSecret { get; set; } = "";
    /// <summary>
    /// Yeni oluşturulan Standart rate plan'a <c>meal_type</c> (room_only / bed_and_breakfast) eklensin mi
    /// (docs/RATE_PLAN_BOARD_TYPES.md karar 9). Ceviz staging denemesi geçene kadar kapalı. Var olan planlara yazım
    /// bu ayardan bağımsızdır: yalnız operatör düğmesiyle ve bağlı OTA kanalı yokken yapılır.
    /// </summary>
    public bool SendMealType { get; set; }

    public void Validate()
    {
        if (!Guid.TryParse(PropertyId, out _) || string.IsNullOrWhiteSpace(ApiKey))
            throw new ChannexStagingException("Sunucuda Channex__PropertyId ve Channex__ApiKey ayarlarını tanımlayın.");
        if (!Enum.IsDefined(Environment))
            throw new ChannexStagingException("Channex ortamı yalnız Staging veya Production olabilir.");
        if (HorizonDays is < 1 or > 500)
            throw new ChannexStagingException("Channex HorizonDays 1–500 arasında olmalıdır.");
        if (!string.IsNullOrEmpty(WebhookSecret) && WebhookSecret.Length is < 32 or > 256)
            throw new ChannexStagingException("Webhook gizli anahtarı 32–256 karakter arasında olmalıdır.");
        _ = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
    }

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId)));
}

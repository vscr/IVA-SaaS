namespace IVA.HotelManagement.Core.Constants;

public static class ModuleKeys
{
    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        [IcalSync] = "iCal senkronizasyonu", [Agency] = "Acente portalı",
        [ExtraServices] = "Ek hizmetler", [PdfConfirmation] = "PDF onay belgesi",
        [OnlinePayment] = "Online ödeme",
        [ChannelChannex] = "Channex kanal yöneticisi",
        [PassportOcr] = "Pasaport/kimlik okuma (OCR)"
    };

    public static bool IsModuleSetting(string key) =>
        SettingKeys.Values.Contains(key, StringComparer.OrdinalIgnoreCase);

    public static HashSet<string> ReadAllowed(string? json)
    {
        try
        {
            return (System.Text.Json.JsonSerializer.Deserialize<string[]>(json ?? "[]") ?? [])
                .Where(k => k != null && SettingKeys.ContainsKey(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>Otelin kayıtlı yetkileri ile her pakette bulunan modüllerin birleşimi; erişim kararı buna göre verilir.</summary>
    public static HashSet<string> ReadEffective(string? json)
    {
        var effective = ReadAllowed(json);
        effective.UnionWith(TenantPackages.IncludedModules);
        return effective;
    }

    public const string IcalSync = "ical_sync";
    public const string Agency = "agency";
    public const string ExtraServices = "extra_services";
    public const string PdfConfirmation = "pdf_confirmation";
    public const string OnlinePayment = "online_payment";

    /// <summary>
    /// Channex resmi kanal yöneticisi entegrasyonu (staging senkron + rezervasyon işleme).
    /// Kapalıyken Channex ekranları
    /// 404 döner ve arka plan senkron worker'ı çalışmaz.
    /// </summary>
    public const string ChannelChannex = "channel_channex";

    /// <summary>
    /// Günlük KBS'de pasaport (MRZ) ve T.C. kimlik kartı fotoğrafından okuma (Heritage). Platformun Google Cloud Vision hesabıyla
    /// çalışır ve çağrı başına ücretlidir; bu yüzden otel bazında platform açar. Kapalıyken okuma alanları görünmez, uç noktalar reddeder.
    /// </summary>
    public const string PassportOcr = "passport_ocr";

    public static readonly IReadOnlyDictionary<string, string> SettingKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [IcalSync] = "module_ical_sync_enabled",
        [Agency] = "module_agency_enabled",
        [ExtraServices] = "module_extra_services_enabled",
        [PdfConfirmation] = "module_pdf_confirmation_enabled",
        [OnlinePayment] = "payment_online_enabled",
        [ChannelChannex] = "module_channel_channex_enabled",
        [PassportOcr] = "module_passport_ocr_enabled"
    };

    public static string ToSettingKey(string moduleKeyOrSettingKey)
    {
        if (SettingKeys.TryGetValue(moduleKeyOrSettingKey, out var settingKey))
            return settingKey;

        return moduleKeyOrSettingKey;
    }
}

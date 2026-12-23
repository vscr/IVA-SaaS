using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Rezervasyon kanalı (Channex) bağlantı sorunu otel sahibine tek, sade cümleyle söylenir (Panel planı #7, 14.11.2026).
/// Ham teknik metin (ör. "Channex HTTP 401", API anahtarı talimatı) otel panelinde gösterilmez; platformun otel
/// detayında (Platform/Detail, Channex kartı) ve uygulama günlüğünde kalır. Panelde ayrı bir destek iletişim
/// adresi olmadığından yalnız metin verilir.
/// </summary>
public static class ChannelProblemNotice
{
    public const string Owner = "Rezervasyon kanalı bağlantısında sorun var. Destek ekibine bildirin.";

    /// <summary>Platform kurulumu (alan adı, bağlantı bilgileri vb.) eksikken sahibe gösterilen tek cümle. Eksiklerin
    /// teknik listesi yalnız platformun Channex kurulum ekranında görünür.</summary>
    public const string SetupPending = "Rezervasyon kanalı bağlantısı henüz tamamlanmadı; destek ekibimiz kuruyor.";

    /// <summary>Kanal eşitlemesi aynı anda çalışırken (Channex kilidi meşgul) sahip işlemi kaydedilmez.</summary>
    public const string Busy = "Rezervasyon kanalıyla eşitleme sürüyor; değişiklik kaydedilmedi. Birkaç saniye sonra tekrar deneyin.";

    /// <summary>Kanal bağlantısı sahip işlemini başka bir nedenle durdurduğunda gösterilen sade cümle.</summary>
    public const string Rejected = "Rezervasyon kanalı bu işlemi şu an kabul etmiyor; değişiklik kaydedilmedi. Sorun sürerse destek ekibine bildirin.";

    /// <summary>Kayıtlı teknik hata varsa sahibe gösterilecek sade metin; hata yoksa null.</summary>
    public static string? ForOwner(string? technicalError) => string.IsNullOrWhiteSpace(technicalError) ? null : Owner;

    /// <summary>Sahip işlemini durduran kanal istisnası için sade metin. Teknik metin (ex.Message) sahibe gösterilmez.</summary>
    public static string ForOwner(ChannexStagingException ex) => ex.IsLockBusy ? Busy : Rejected;

    /// <summary>
    /// Otel paneli denetleyicileri için: teknik nedeni günlüğe yazar (OperationalLogFormatter yalnız Reason alanını
    /// kayda alır; ChannexStagingException metni koddan üretilir), sahibe sade cümleyi döner.
    /// </summary>
    public static string ChannelProblem(this ControllerBase controller, ChannexStagingException ex)
    {
        var logger = controller.HttpContext?.RequestServices?.GetService(typeof(ILoggerFactory)) is ILoggerFactory factory
            ? factory.CreateLogger(typeof(ChannelProblemNotice).FullName!) : null;
        logger?.LogWarning("Owner action stopped by channel connection: {Reason}", ex.Message);
        return ForOwner(ex);
    }
}

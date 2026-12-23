using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Heritage tanım listesi kaydı (27.09.2026): rezervasyon kaynağı ya da ödeme yöntemi (eskiden enum).
/// <para>
/// <b>Kod</b> kayıtlarda saklanan değerdir (Reservation.Source / PaymentMethod, PaymentEntry.Method) ve değişmez.
/// <b>Sistem</b> (korumalı) kayıtların kodunu yazılım kullanır: silinemez, pasife alınamaz, yalnız adı ve sırası düzenlenir.
/// Diğerleri (OTA'lar dahil) serbesttir; kullanılıyorsa silinemez, pasife alınır. Yalnız Türkçe ad (panel dili);
/// misafire giden sayfalar çeviri anahtarını kullanır. SaaS: otele ait, kod otel içinde tekil.
/// </para>
/// </summary>
public class LookupItem : BaseEntity
{
    public LookupKind Kind { get; set; }
    public string Code { get; set; } = string.Empty;
    public string NameTr { get; set; } = string.Empty;
    public bool IsSystem { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}

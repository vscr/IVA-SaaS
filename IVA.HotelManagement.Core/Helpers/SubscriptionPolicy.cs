using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Helpers;

public enum SubscriptionAccess { Unconfigured, NotStarted, Active, Expiring, Grace, Expired, Suspended, Cancelled }

public sealed record SubscriptionStatus(SubscriptionAccess Access, string Label, string Message)
{
    public bool IsReadOnly => Access is SubscriptionAccess.NotStarted or SubscriptionAccess.Expired
        or SubscriptionAccess.Suspended or SubscriptionAccess.Cancelled;
    public bool ShowBanner => Access != SubscriptionAccess.Active;
}

public static class SubscriptionPolicy
{
    public const int WarningDays = 14;
    public const int GraceDays = 14;

    // Evaluate ile aynı sınırlar (platform lisans ekranı ve wwwroot/js/license-dates.js bunları gösterir):
    // uyarının ilk günü (dönem sonu dahil son WarningDays gün), toleransın son günü ve salt okunurluğun ilk günü.
    // Uç tarihlerde (ör. 31.12.9999 "süresiz") taşmaz, takvim sınırında kalır.
    public static DateOnly WarningStart(DateOnly periodEnd) => Shift(periodEnd, 1 - WarningDays);
    public static DateOnly GraceEnd(DateOnly periodEnd) => Shift(periodEnd, GraceDays);
    public static DateOnly ReadOnlyFrom(DateOnly periodEnd) => Shift(periodEnd, GraceDays + 1);
    public static DateOnly Shift(DateOnly day, int days) =>
        DateOnly.FromDayNumber((int)Math.Clamp((long)day.DayNumber + days, DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber));

    public static SubscriptionStatus Evaluate(TenantSubscription? subscription, DateOnly today)
    {
        if (subscription == null)
            return new(SubscriptionAccess.Unconfigured, "Lisans tanımlanmamış", "İlk lisans henüz tanımlanmadı. Panel kullanımı açık; lisansı platform yöneticisi tanımlar.");
        if (subscription.State == SubscriptionState.Suspended)
            return new(SubscriptionAccess.Suspended, "Lisans askıda", "Lisans askıya alındığı için panel salt okunur. Platform yöneticisiyle iletişime geçin.");
        if (subscription.State == SubscriptionState.Cancelled)
            return new(SubscriptionAccess.Cancelled, "Lisans iptal edildi", "Lisans iptal edildiği için panel salt okunur. Platform yöneticisiyle iletişime geçin.");
        if (today < subscription.PeriodStart)
            return new(SubscriptionAccess.NotStarted, "Lisans dönemi başlamadı", $"Lisans {subscription.PeriodStart:dd.MM.yyyy} tarihinde başlar; panel salt okunur.");
        var afterEnd = today.DayNumber - subscription.PeriodEnd.DayNumber;
        if (afterEnd > GraceDays)
            return new(SubscriptionAccess.Expired, "Lisans süresi doldu", "Lisans tolerans süresi dolduğu için panel salt okunur. Raporlar ve dışa aktarımlar kullanılabilir.");
        if (afterEnd > 0)
            return new(SubscriptionAccess.Grace, "Lisans tolerans süresinde", $"Lisans dönemi bitti. Panelin salt okunur olmasına {GraceDays - afterEnd + 1} gün kaldı; lisansı yenilemek için platform yöneticisiyle iletişime geçin.");
        var remaining = 1 - afterEnd; // End date is included: exactly the final fourteen local calendar days.
        if (remaining <= WarningDays)
            return new(SubscriptionAccess.Expiring, "Lisans yenileme zamanı", $"Lisans {subscription.PeriodEnd:dd.MM.yyyy} günü dahil geçerli; dönem bitimine {remaining} gün kaldı.");
        return new(SubscriptionAccess.Active, "Lisans geçerli", $"Lisans {subscription.PeriodEnd:dd.MM.yyyy} günü dahil geçerli.");
    }
}

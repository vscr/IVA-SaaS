using IVA.HotelManagement.Infrastructure.Services.Channels;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Günlük tam ARI yenilemesi otelin Channex saat diliminde 03:00–05:00 arasında, günde bir kez; hiç yapılmadıysa/geçersiz
// kılındıysa hemen, pencere kaçırılırsa 48 saat sonra.
public sealed class ChannexFullRefreshWindowTests
{
    private const string Istanbul = "Europe/Istanbul";   // UTC+3, yaz saati yok
    private const string Tokyo = "Asia/Tokyo";           // UTC+9, yaz saati yok

    // İstanbul yerel saati → UTC.
    private static DateTime Local(int day, int hour, int minute = 0) =>
        new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc).AddHours(-3);

    [Fact]
    public void Missing_or_invalidated_full_push_is_due_immediately()
    {
        Assert.True(ChannexSyncService.FullRefreshDue(null, Local(12, 14), Istanbul, 0));
    }

    [Fact]
    public void Refresh_runs_once_inside_the_night_window_of_the_hotel_time_zone()
    {
        var yesterday = Local(11, 3, 10);
        Assert.False(ChannexSyncService.FullRefreshDue(yesterday, Local(11, 14), Istanbul, 0));    // gün içinde değil
        Assert.False(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 2, 59), Istanbul, 0)); // pencere öncesi
        Assert.True(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 3), Istanbul, 0));
        Assert.True(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 4, 59), Istanbul, 0));
        Assert.False(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 5), Istanbul, 0));     // bitiş hariç

        // O yerel gün pencerede yapıldıysa tekrar yok; pencere öncesindeki (ör. elle) tam gönderim pencereyi kapatmaz.
        Assert.False(ChannexSyncService.FullRefreshDue(Local(12, 3, 5), Local(12, 4, 30), Istanbul, 0));
        Assert.True(ChannexSyncService.FullRefreshDue(Local(12, 2), Local(12, 3, 30), Istanbul, 0));
    }

    [Fact]
    public void Each_connection_starts_at_a_fixed_minute_within_the_first_ninety_minutes()
    {
        var yesterday = Local(11, 4);
        Assert.False(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 3, 36), Istanbul, 1));
        Assert.True(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 3, 37), Istanbul, 1));
        Assert.False(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 4, 13), Istanbul, 2));
        Assert.True(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 4, 14), Istanbul, 2));
        for (var id = 0; id < 500; id++)
            Assert.True(ChannexSyncService.FullRefreshDue(yesterday, Local(12, 4, 30), Istanbul, id));
    }

    [Fact]
    public void Missed_window_falls_back_to_forty_eight_hours()
    {
        Assert.False(ChannexSyncService.FullRefreshDue(Local(10, 13), Local(12, 12, 59), Istanbul, 0));
        Assert.True(ChannexSyncService.FullRefreshDue(Local(10, 12, 59), Local(12, 13), Istanbul, 0));
    }

    [Fact]
    public void Window_follows_the_configured_time_zone()
    {
        // 18:30 UTC = Tokyo 03:30 (ertesi gün), İstanbul 21:30.
        var now = new DateTime(2026, 11, 11, 18, 30, 0, DateTimeKind.Utc);
        var last = now.AddHours(-24);
        Assert.True(ChannexSyncService.FullRefreshDue(last, now, Tokyo, 0));
        Assert.False(ChannexSyncService.FullRefreshDue(last, now, Istanbul, 0));
        // Kayıtlı UTC değeri Kind=Unspecified gelse de UTC sayılır.
        Assert.True(ChannexSyncService.FullRefreshDue(DateTime.SpecifyKind(last, DateTimeKind.Unspecified),
            DateTime.SpecifyKind(now, DateTimeKind.Unspecified), Tokyo, 0));
    }
}

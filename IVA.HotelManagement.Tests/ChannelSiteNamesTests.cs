using IVA.HotelManagement.Web.Services;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026: Kanal Yönetimi "Bağlı siteler" ve son rezervasyon kanal adı. Ham kanal kodu sahibe basılmaz.
public sealed class ChannelSiteNamesTests
{
    [Theory]
    [InlineData("crs-offline")] [InlineData("CRS-Offline")] [InlineData("crs")] [InlineData("offline")]
    [InlineData("channex")] [InlineData("Channex")] [InlineData("")] [InlineData("   ")] [InlineData(null)]
    [InlineData("crs_offline")] [InlineData("GBG")]
    public void InternalAndEmptyCodesAreNotSites(string? code)
    {
        Assert.True(ChannelSiteNames.IsInternal(code));
        Assert.Null(ChannelSiteNames.KnownSite(code));
        Assert.Null(ChannelSiteNames.ConnectedSite(code));
        Assert.Equal(ChannelSiteNames.ChannelManager, ChannelSiteNames.Booking(code));
    }

    [Theory]
    [InlineData("booking", "Booking.com")] [InlineData("BookingCom", "Booking.com")] [InlineData("booking_com", "Booking.com")]
    [InlineData("Booking.com", "Booking.com")] [InlineData("BOOKING.COM", "Booking.com")] [InlineData("BDC", "Booking.com")]
    [InlineData("airbnb", "Airbnb")] [InlineData("AirBNB", "Airbnb")] [InlineData("ABB", "Airbnb")]
    [InlineData("Expedia", "Expedia")] [InlineData("hotels", "Expedia")] [InlineData("Hotels.com", "Expedia")]
    [InlineData("Agoda", "Agoda")] [InlineData("VRBO", "Vrbo")] [InlineData("HomeAway", "Vrbo")]
    [InlineData("GoogleHotelARI", "Google")] [InlineData("Trip.com", "Trip.com")] [InlineData("Ctrip", "Trip.com")]
    [InlineData("hostelworld", "Hostelworld")] [InlineData(" booking ", "Booking.com")]
    public void KnownCodesBecomeReadableNames(string code, string expected)
    {
        Assert.Equal(expected, ChannelSiteNames.KnownSite(code));
        Assert.Equal(expected, ChannelSiteNames.ConnectedSite(code));
        Assert.Equal(expected, ChannelSiteNames.Booking(code));
    }

    [Theory]
    [InlineData("HRZ")] [InlineData("SomeNewOta")] [InlineData("x-raw_code.42")]
    public void UnknownCodeIsNeverPrintedRaw(string code)
    {
        Assert.Null(ChannelSiteNames.KnownSite(code));
        Assert.Equal(ChannelSiteNames.OtherSite, ChannelSiteNames.ConnectedSite(code));
        Assert.Equal(ChannelSiteNames.UnknownSite, ChannelSiteNames.Booking(code));
        Assert.DoesNotContain(code, ChannelSiteNames.ConnectedSite(code)!);
    }

    [Fact]
    public void OrderIsDistinctAlphabeticalWithOtherLast()
    {
        Assert.Equal(["Airbnb", "Booking.com", ChannelSiteNames.OtherSite],
            ChannelSiteNames.Order([ChannelSiteNames.OtherSite, "Booking.com", null, "Airbnb", "booking.com"]));
    }
}

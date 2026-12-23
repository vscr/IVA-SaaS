using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Web.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class GuestRoomGroupingTests
{
    [Fact]
    public void SameTypeAndOfferShareOneCardAndTheFirstRoomSuppliesMedia()
    {
        var first = Room(1);
        first.ImageUrl = "/images/first.jpg";
        var second = Room(2);
        second.ImageUrl = "/images/second.jpg";
        var group = Assert.Single(RoomGrouping.Group(new[] { first, second }, r => r, r => r.CurrentPrice));

        Assert.Equal(new[] { 1, 2 }, group.Select(r => r.Id));
        Assert.Equal("Deniz", RoomGrouping.DisplayName(group[0], group.Count));
        Assert.Equal("/images/first.jpg", group[0].ImageUrl);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("no-type")]
    [InlineData("view")]
    [InlineData("bed")]
    [InlineData("capacity")]
    [InlineData("children")]
    [InlineData("area")]
    [InlineData("breakfast")]
    [InlineData("amenities")]
    [InlineData("price")]
    [InlineData("deposit")]
    public void RoomsRemainSeparateWhenGuestOfferDiffers(string difference)
    {
        var first = Room(1);
        var second = Room(2);
        switch (difference)
        {
            case "type": second.RoomTypeId = 8; break;
            case "no-type": first.RoomTypeId = second.RoomTypeId = null; break;
            case "view": second.ViewDescription = "Bahçe"; break;
            case "bed": second.BedLayout = "Tek kişilik"; break;
            case "capacity": second.Capacity = 3; break;
            case "children": second.MaxChildren = 2; break;
            case "area": second.AreaSqm = 22; break;
            case "breakfast": second.PriceIncludesBreakfast = true; break;
            case "amenities": second.Amenities.Add(new() { Name = "Wi-Fi" }); break;
            case "price": second.CurrentPrice += 50; break;
        }

        var groups = RoomGrouping.Group(new[] { first, second }, r => r,
            r => (r.CurrentPrice, Deposit: r.Id == second.Id && difference == "deposit" ? 150m : 100m));

        Assert.Equal(2, groups.Count);
        Assert.All(groups, group => Assert.Equal(group[0].Name, RoomGrouping.DisplayName(group[0], group.Count)));
    }

    private static RoomListDto Room(int id) => new()
    {
        Id = id, RoomTypeId = 7, RoomTypeName = "Deniz", Name = $"Oda {id}",
        Capacity = 2, MaxChildren = 1, AreaSqm = 20, CurrentPrice = 500
    };
}

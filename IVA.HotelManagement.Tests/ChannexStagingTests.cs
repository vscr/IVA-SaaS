using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Services;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexStagingTests
{
    private const string PropertyId = "11111111-1111-1111-1111-111111111111";
    private const string RoomId = "22222222-2222-2222-2222-222222222222";
    private const string OtherRoomId = "33333333-3333-3333-3333-333333333333";
    private const string RateId = "44444444-4444-4444-4444-444444444444";
    private const string OtherPropertyId = "55555555-5555-5555-5555-555555555555";
    private static readonly ChannexTestProperty Property = new(PropertyId, "Test Hotel", "TRY");
    private static ChannexInventory Inventory => new(Property,
        [new(RoomId, PropertyId, "Room 101", 1, 2, "room")],
        [new(RateId, PropertyId, RoomId, "Standard", "TRY", "per_room", "manual")]);

    [Fact]
    public async Task ReadsAllPagesAndUsesPropertyFilterAndStagingHeader()
    {
        var calls = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("staging.channex.io", request.RequestUri!.Host);
            Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("user-api-key")));
            var url = Uri.UnescapeDataString(request.RequestUri.ToString());
            calls.Add(url);
            Assert.Contains($"filter[property_id]={PropertyId}", url);
            return url.Contains("room_types")
                ? Page([RoomResource(url.Contains("pagination[page]=1") ? RoomId : OtherRoomId)], 2)
                : Page([RateResource()], 1);
        }));
        var result = await new ChannexStagingClient(http).GetInventoryAsync("test-key", Property, default);
        Assert.Equal(2, result.RoomTypes.Count);
        Assert.Single(result.RatePlans);
        Assert.Equal(3, calls.Count);
        Assert.Equal(RoomId, result.RatePlans[0].RoomTypeId);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task HttpErrorsDoNotExposeResponseBody(int status)
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage((HttpStatusCode)status)
        { Content = new StringContent("private-upstream-detail") }));
        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => new ChannexStagingClient(http).GetPropertiesAsync("test-key", default));
        Assert.DoesNotContain("private-upstream-detail", error.Message);
        Assert.DoesNotContain("test-key", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc\r\ninjected: value")]
    public async Task InvalidKeyDoesNotSendRequest(string key)
    {
        using var http = new HttpClient(new Handler(_ => throw new Exception("Unexpected network request")));
        await Assert.ThrowsAsync<ChannexStagingException>(() => new ChannexStagingClient(http).GetPropertiesAsync(key, default));
    }

    [Fact]
    public async Task RejectsInventoryFromAnotherProperty()
    {
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("room_types")
            ? Page([RoomResource(RoomId, OtherPropertyId)], 1) : Page([], 0)));
        await Assert.ThrowsAsync<ChannexStagingException>(() => new ChannexStagingClient(http).GetInventoryAsync("test-key", Property, default));
    }

    [Fact]
    public async Task RejectsRateWhoseRoomIsNotInInventory()
    {
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("room_types")
            ? Page([RoomResource(RoomId)], 1) : Page([RateResource(OtherRoomId)], 1)));
        await Assert.ThrowsAsync<ChannexStagingException>(() => new ChannexStagingClient(http).GetInventoryAsync("test-key", Property, default));
    }

    [Fact]
    public async Task RepeatedPageFailsInsteadOfReturningPartialInventory()
    {
        using var http = new HttpClient(new Handler(_ => Page([RoomResource(RoomId)], 2)));
        await Assert.ThrowsAsync<ChannexStagingException>(() => new ChannexStagingClient(http).GetInventoryAsync("test-key", Property, default));
    }

    [Fact]
    public async Task EmptyInventoryIsValid()
    {
        using var http = new HttpClient(new Handler(_ => Page([], 0)));
        var result = await new ChannexStagingClient(http).GetInventoryAsync("test-key", Property, default);
        Assert.Empty(result.RoomTypes);
        Assert.Empty(result.RatePlans);
    }

    [Fact]
    public void ValidMappingReturnsSelectedRate()
    {
        Assert.Equal(RateId, ChannexMappingRules.Validate(Inventory, new Room { Capacity = 2 }, RoomId, RateId).Id);
    }

    [Fact]
    public void RejectsRateFromDifferentRoom()
    {
        var inventory = Inventory with { RatePlans = [Inventory.RatePlans[0] with { RoomTypeId = OtherRoomId }] };
        Assert.Throws<ChannexStagingException>(() => ChannexMappingRules.Validate(inventory, new Room { Capacity = 2 }, RoomId, RateId));
    }

    [Fact]
    public void RejectsForgedRateId()
    {
        Assert.Throws<ChannexStagingException>(() => ChannexMappingRules.Validate(Inventory, new Room { Capacity = 2 }, RoomId, Guid.NewGuid().ToString()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void RejectsRoomPoolsInOneToOneMapping(int count)
    {
        var inventory = Inventory with { RoomTypes = [Inventory.RoomTypes[0] with { CountOfRooms = count }] };
        Assert.Throws<ChannexStagingException>(() => ChannexMappingRules.Validate(inventory, new Room { Capacity = 2 }, RoomId, RateId));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void RejectsInactiveOrInsufficientCapacityRoom(bool active, int capacity)
    {
        Assert.Throws<ChannexStagingException>(() => ChannexMappingRules.Validate(Inventory, new Room { IsActive = active, Capacity = capacity }, RoomId, RateId));
    }

    [Fact]
    public void InventorySnapshotCannotBeUsedByAnotherUserOrGuessedToken()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new ChannexInventoryCache(new IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantMemoryCache(
            memory, IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext()));
        var token = cache.Store("admin-a", Inventory);
        Assert.NotNull(cache.Get("admin-a", token));
        Assert.Null(cache.Get("admin-b", token));
        Assert.Null(cache.Get("admin-a", "invalid"));
        Assert.Null(cache.Get("", token));
    }

    private static object RoomResource(string id, string propertyId = PropertyId) => new
    {
        id, attributes = new { title = "Room 101", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
        relationships = new { property = new { data = new { id = propertyId } } }
    };
    private static object RateResource(string roomId = RoomId) => new
    {
        id = RateId, attributes = new { title = "Standard", currency = "TRY", sell_mode = "per_room", rate_mode = "manual" },
        relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = roomId } } }
    };
    private static HttpResponseMessage Page(object[] data, int total) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(new { data, meta = new { total } })) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
